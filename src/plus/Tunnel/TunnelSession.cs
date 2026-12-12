using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using MwbPlus.Audio;
using MwbPlus.AudioApp;
using MwbPlus.Relay;

namespace MwbPlus.Tunnel;

public sealed record TunnelOptions(string Key, IPAddress ListenAddress, IPAddress DialAddress, int[] Ports, int MaxStreams)
{
    /// <summary>Outbound frame pacing. The relay closes a connection that exceeds 500 frames/s (burst 1000), so stay below it.</summary>
    public double SendRatePerSecond { get; init; } = 400;
    public double SendBurst { get; init; } = 400;
    /// <summary>Per-stream flow-control window in bytes: the most a peer may send that this side has not yet written locally.</summary>
    public int Window { get; init; } = 64 * 1024;
    public TimeSpan HandshakeRetry { get; init; } = TimeSpan.FromMilliseconds(500);
    public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan DialTimeout { get; init; } = TimeSpan.FromSeconds(5);
    /// <summary>Streams to this port (MWB's message port, 15101: mouse and keyboard) are sent before every other stream's frames.</summary>
    public int PriorityPort { get; init; } = 15101;
    public TimeSpan ReadyInterval { get; init; } = TimeSpan.FromMilliseconds(250);
}

/// <summary>One authenticated session with the peer tunnel: multiplexes local TCP connections as streams inside sealed
/// FrameType.Control frames. Even stream ids belong to the handshake initiator, odd ids to the responder.</summary>
public sealed class TunnelSession : IAsyncDisposable
{
    const int AuthFailLimit = 3, LoggedBadFrames = 20, MaxPendingResets = 256, HighRunLimit = 8;
    readonly TunnelOptions _o;
    readonly FrameSealer _sealer;
    readonly FrameOpener _opener;
    readonly Func<ReadOnlyMemory<byte>, CancellationToken, Task> _send;
    readonly Action<string> _log;
    readonly CancellationTokenSource _cts = new();
    // shortcut: unbounded queues, but Data in them is bounded by the credit windows (MaxStreams x Window) and control frames
    // are at most one per inbound peer frame; switch to bounded queues if a non-credit producer is ever added.
    // Two queues behind one signal: the writer drains _high (PriorityPort streams, Ready) before _low, so input never waits
    // behind a clipboard transfer, but after HighRunLimit high frames in a row it sends one waiting _low frame, so steady
    // input cannot starve clipboard data, Credit or Close. Per-stream order holds because a stream always uses the same queue.
    readonly ConcurrentQueue<byte[]> _high = new(), _low = new();
    readonly SemaphoreSlim _items = new(0);
    readonly ConcurrentDictionary<uint, Stream> _streams = new();
    readonly object _openGate = new();
    readonly Task _writer, _ready;
    readonly uint _peerParity;
    long _nextLocal, _lastPeer = -1;
    long _lastReadyReplyTs = -1;  // Stopwatch timestamp of the last Ready(true) reply
    int _queued, _pendingResets;  // frames in _out; Resets in _out
    volatile bool _verified;
    string? _fault;

    public int AuthFailures, BadFrames, LateFrames, Refused, StreamsOpened;
    public long BytesSent, BytesReceived;
    public bool Verified => _verified;
    public bool Faulted => Volatile.Read(ref _fault) != null;
    public string? FaultReason => Volatile.Read(ref _fault);
    public int ActiveStreams => _streams.Count;
    public int QueuedFrames => Volatile.Read(ref _queued);

    public TunnelSession(TunnelOptions options, HandshakeResult hs, Func<ReadOnlyMemory<byte>, CancellationToken, Task> send, Action<string> log)
    {
        (_o, _send, _log) = (options, send, log);
        (_sealer, _opener) = CreateCrypto(options.Key, hs);
        _nextLocal = hs.IsInitiator ? 0 : 1;
        _peerParity = hs.IsInitiator ? 1u : 0u;
        _writer = Task.Run(WriterLoopAsync);
        _ready = Task.Run(ReadyLoopAsync);
    }

    /// <summary>Same role/salt/direction scheme as AudioSession: fresh per-session salts give fresh AES-GCM keys per direction.</summary>
    public static (FrameSealer Sealer, FrameOpener Opener) CreateCrypto(string key, HandshakeResult hs)
    {
        byte sendDir = (byte)(hs.IsInitiator ? 0 : 1), recvDir = (byte)(1 - sendDir);
        uint local = hs.IsInitiator ? 1u : 2u, peer = 3 - local;
        var (a, b) = hs.IsInitiator ? (hs.LocalSalt, hs.PeerSalt) : (hs.PeerSalt, hs.LocalSalt);
        return (new FrameSealer(SessionKeys.Derive(key, local, peer, sendDir, a, b), sendDir),
                new FrameOpener(SessionKeys.Derive(key, peer, local, recvDir, a, b), recvDir));
    }

    // ---- outbound ----

    bool IsHigh(byte[] mux, int? port) => mux[0] == (byte)MuxOp.Ready
        || (port ?? (_streams.TryGetValue(BinaryPrimitives.ReadUInt32BigEndian(mux.AsSpan(1)), out var s) ? s.Port : -1)) == _o.PriorityPort;

    void Enqueue(byte[] mux, int? port = null)
    {
        bool reset = mux[0] == (byte)MuxOp.Reset;
        Interlocked.Increment(ref _queued);
        if (reset) Interlocked.Increment(ref _pendingResets);
        (IsHigh(mux, port) ? _high : _low).Enqueue(mux);
        _items.Release();
    }

    async Task WriterLoopAsync()
    {
        var bucket = new TokenBucket(_o.SendRatePerSecond, _o.SendBurst);
        int highRun = 0;
        try
        {
            while (true)
            {
                await _items.WaitAsync(_cts.Token).ConfigureAwait(false);
                byte[]? p;
                if (highRun >= HighRunLimit && _low.TryDequeue(out p)) highRun = 0;
                else if (_high.TryDequeue(out p)) highRun++;
                else if (_low.TryDequeue(out p)) highRun = 0;
                else continue;
                Interlocked.Decrement(ref _queued);
                if (p[0] == (byte)MuxOp.Reset) Interlocked.Decrement(ref _pendingResets);
                while (!bucket.TryTake()) await Task.Delay(2, _cts.Token).ConfigureAwait(false);
                await _send(_sealer.Seal(FrameType.Control, 0, p), _cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested) { }
        catch (Exception e) { Fault($"relay send failed: {e.Message}"); }
    }

    /// <summary>Key confirmation: repeat Ready until an authentic frame arrives (the first may be dropped while the peer is still
    /// finishing its handshake). A Ready saying "not heard yet" is answered once, so the exchange always terminates.</summary>
    async Task ReadyLoopAsync()
    {
        try
        {
            while (!_verified)
            {
                Enqueue(Mux.Ready(false));
                await Task.Delay(_o.ReadyInterval, _cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested) { }
    }

    void Fault(string reason)
    {
        if (Interlocked.CompareExchange(ref _fault, reason, null) == null) _log($"session fault: {reason}");
    }

    // ---- inbound (one caller at a time) ----

    /// <summary>Handles one frame from the relay. Never throws: anything invalid is dropped and counted.</summary>
    public void Process(ReadOnlyMemory<byte> wire)
    {
        try { ProcessCore(wire.Span); }
        catch (Exception e) // defensive: a bug on one frame must not stop the inbound pump for every stream
        {
            Interlocked.Increment(ref BadFrames);
            _log($"inbound frame handling failed: {e}");
        }
    }

    void ProcessCore(ReadOnlySpan<byte> wire)
    {
        switch (_opener.TryOpen(wire, out var f))
        {
            case OpenResult.AuthFailed:
                if (Interlocked.Increment(ref AuthFailures) >= AuthFailLimit && !_verified)
                    Fault("AUTH-FAIL: the peer's frames fail authentication (different key on the two sides?)");
                return;
            case OpenResult.Malformed: Bad("malformed frame"); return;
            case OpenResult.Replay: Bad("replayed frame"); return;
        }
        if (f.Type != FrameType.Control || !Mux.TryDecode(f.Payload.Span, out var m)) { Bad("authentic frame that is not a valid tunnel frame"); return; }
        if (!_verified) { _verified = true; _log("peer key confirmed; tunnel ready"); } // only the right key can produce an authentic frame

        switch (m.Op)
        {
            case MuxOp.Ready:
                if (m.Value == 0 && ReadyReplyDue()) Enqueue(Mux.Ready(true));
                return;
            case MuxOp.Open:
                OnPeerOpen(m.StreamId, (int)m.Value);
                return;
        }
        if (!_streams.TryGetValue(m.StreamId, out var s))
        {
            if (IsPastId(m.StreamId)) Interlocked.Increment(ref LateFrames); // in flight when the stream ended: normal
            else Bad($"{m.Op} for stream {m.StreamId}, which was never opened");
            return;
        }
        switch (m.Op)
        {
            case MuxOp.Data:
                if (s.PeerClosed) { Violation(s, "data after close"); return; }
                if (Interlocked.Add(ref s.RecvAllowed, -m.Body.Length) < 0) { Violation(s, "data beyond the flow-control window"); return; }
                Interlocked.Add(ref BytesReceived, m.Body.Length);
                s.Inbound.Writer.TryWrite(m.Body);
                return;
            case MuxOp.Close:
                if (s.PeerClosed) { Bad($"duplicate close for stream {s.Id}"); return; }
                s.PeerClosed = true;
                s.Inbound.Writer.TryComplete();
                return;
            case MuxOp.Reset:
                _log($"stream {s.Id} (port {s.Port}): reset by the peer");
                Abort(s, notifyPeer: false);
                return;
            case MuxOp.Credit:
                if (m.Value > _o.Window || Interlocked.Add(ref s.SendCredit, (int)m.Value) > _o.Window) { Violation(s, "credit beyond the window"); return; }
                s.CreditSignal.Release();
                return;
        }
    }

    /// <summary>At most one Ready reply per ReadyInterval, so a peer repeating Ready(0) cannot grow the send queue.</summary>
    bool ReadyReplyDue()
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp(), last = Interlocked.Read(ref _lastReadyReplyTs);
        return (last < 0 || System.Diagnostics.Stopwatch.GetElapsedTime(last, now) >= _o.ReadyInterval)
            && Interlocked.CompareExchange(ref _lastReadyReplyTs, now, last) == last;
    }

    bool IsPastId(uint id) => (id & 1) == _peerParity ? id <= Interlocked.Read(ref _lastPeer) : id < Interlocked.Read(ref _nextLocal);

    void Bad(string what)
    {
        int n = Interlocked.Increment(ref BadFrames);
        if (n <= LoggedBadFrames) _log($"dropped inbound frame: {what}{(n == LoggedBadFrames ? " (further drops are only counted)" : "")}");
    }

    void Violation(Stream s, string what)
    {
        Bad($"stream {s.Id}: {what}; resetting it");
        Abort(s, notifyPeer: true);
    }

    void OnPeerOpen(uint id, int port)
    {
        if ((id & 1) != _peerParity || id <= Interlocked.Read(ref _lastPeer)) { Bad($"open with an invalid or reused stream id {id}"); return; }
        Interlocked.Exchange(ref _lastPeer, id);
        if (!_o.Ports.Contains(port)) { Refuse(id, $"peer asked for port {port}, which this tunnel does not offer"); return; }
        Stream? s = null;
        lock (_openGate)
        {
            if (_streams.Count < _o.MaxStreams) _streams[id] = s = new Stream(id, port, _o.Window);
        }
        if (s == null) { Refuse(id, $"stream limit ({_o.MaxStreams}) reached; refused the peer's stream on port {port}"); return; }
        Interlocked.Increment(ref StreamsOpened);
        _ = DialAsync(s);
    }

    void Refuse(uint id, string why)
    {
        Interlocked.Increment(ref Refused);
        _log(why);
        if (Volatile.Read(ref _pendingResets) >= MaxPendingResets) { Bad($"refusal of stream {id} not answered: too many Resets already queued"); return; }
        Enqueue(Mux.Reset(id));
    }

    // ---- streams ----

    /// <summary>Takes ownership of an accepted local connection. False (socket untouched) when the session is not ready or full.</summary>
    public bool TryOpenLocal(Socket socket, int port)
    {
        if (!_verified || Faulted) return false;
        Stream s;
        lock (_openGate)
        {
            if (_streams.Count >= _o.MaxStreams)
            {
                Interlocked.Increment(ref Refused);
                _log($"stream limit ({_o.MaxStreams}) reached; refused a local connection on port {port}");
                return false;
            }
            var id = (uint)_nextLocal;
            Interlocked.Add(ref _nextLocal, 2);
            _streams[id] = s = new Stream(id, port, _o.Window) { Sock = socket };
            Enqueue(Mux.Open(id, (ushort)port)); // inside the lock: Open is queued before any of this stream's Data
        }
        Interlocked.Increment(ref StreamsOpened);
        StartPumps(s);
        return true;
    }

    async Task DialAsync(Stream s)
    {
        var sock = new Socket(_o.DialAddress.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            using var t = CancellationTokenSource.CreateLinkedTokenSource(s.Cts.Token);
            t.CancelAfter(_o.DialTimeout);
            await sock.ConnectAsync(new IPEndPoint(_o.DialAddress, s.Port), t.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException)
        {
            sock.Dispose();
            if (s.Cts.IsCancellationRequested) return; // the stream was reset or the session ended meanwhile
            Interlocked.Increment(ref Refused);
            _log($"stream {s.Id}: dial {_o.DialAddress}:{s.Port} failed ({(e is SocketException se ? se.SocketErrorCode : "timeout")}); is Mouse Without Borders running?");
            Abort(s, notifyPeer: true);
            return;
        }
        lock (s)
        {
            if (s.Aborted) { sock.Dispose(); return; }
            s.Sock = sock;
        }
        StartPumps(s);
    }

    void StartPumps(Stream s)
    {
        _ = RunPumpAsync(s, ReadPumpAsync, 1);
        _ = RunPumpAsync(s, WritePumpAsync, 2);
    }

    async Task RunPumpAsync(Stream s, Func<Stream, Task> pump, int bit)
    {
        try
        {
            await pump(s).ConfigureAwait(false);
            if ((Interlocked.Or(ref s.DoneMask, bit) | bit) == 3) Release(s);
        }
        catch (Exception) when (s.Cts.IsCancellationRequested) { } // aborted on purpose: errors from its closed socket are expected
        catch (Exception e)
        {
            _log($"stream {s.Id} (port {s.Port}): {e.GetType().Name}: {e.Message}; resetting");
            Abort(s, notifyPeer: true);
        }
    }

    /// <summary>Local socket to peer, never more than the peer's granted credit.</summary>
    async Task ReadPumpAsync(Stream s)
    {
        var buf = new byte[Mux.MaxData];
        var sock = s.Sock!;
        while (true)
        {
            while (Volatile.Read(ref s.SendCredit) <= 0) await s.CreditSignal.WaitAsync(s.Cts.Token).ConfigureAwait(false);
            int n = await sock.ReceiveAsync(buf.AsMemory(0, Math.Min(buf.Length, Volatile.Read(ref s.SendCredit))), SocketFlags.None, s.Cts.Token).ConfigureAwait(false);
            if (n == 0) { Enqueue(Mux.Close(s.Id)); return; } // local half-close
            Interlocked.Add(ref s.SendCredit, -n);
            Interlocked.Add(ref BytesSent, n);
            Enqueue(Mux.Data(s.Id, buf.AsSpan(0, n)));
        }
    }

    /// <summary>Peer to local socket; grants credit back as bytes are written, and half-closes after the peer's Close.</summary>
    async Task WritePumpAsync(Stream s)
    {
        var ns = new NetworkStream(s.Sock!, ownsSocket: false);
        int consumed = 0;
        await foreach (var chunk in s.Inbound.Reader.ReadAllAsync(s.Cts.Token).ConfigureAwait(false))
        {
            await ns.WriteAsync(chunk, s.Cts.Token).ConfigureAwait(false);
            consumed += chunk.Length;
            if (consumed >= _o.Window / 4)
            {
                Interlocked.Add(ref s.RecvAllowed, consumed);
                Enqueue(Mux.Credit(s.Id, (uint)consumed));
                consumed = 0;
            }
        }
        s.Sock!.Shutdown(SocketShutdown.Send);
    }

    /// <summary>Both directions finished cleanly.</summary>
    void Release(Stream s)
    {
        if (!_streams.TryRemove(s.Id, out _)) return;
        lock (s) s.Aborted = true;
        s.Sock?.Dispose();
    }

    void Abort(Stream s, bool notifyPeer)
    {
        if (!_streams.TryRemove(s.Id, out _)) return;
        if (notifyPeer) Enqueue(Mux.Reset(s.Id), s.Port); // s is already out of _streams: pass the port so the Reset cannot overtake its stream's queued Open/Data
        Socket? sock;
        lock (s) { s.Aborted = true; sock = s.Sock; }
        s.Cts.Cancel();
        s.Inbound.Writer.TryComplete();
        sock?.Close(0); // RST, so the local app sees the failure at once instead of waiting
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        foreach (var s in _streams.Values) Abort(s, notifyPeer: false);
        await _writer.ConfigureAwait(false);
        await _ready.ConfigureAwait(false);
        _sealer.Dispose();
        _opener.Dispose();
    }

    sealed class Stream(uint id, int port, int window)
    {
        public readonly uint Id = id;
        public readonly int Port = port;
        public Socket? Sock;      // guarded by lock(this) until the pumps start
        public bool Aborted;      // guarded by lock(this)
        public bool PeerClosed;   // inbound pump only
        public int SendCredit = window, RecvAllowed = window, DoneMask;
        public readonly SemaphoreSlim CreditSignal = new(0);
        public readonly CancellationTokenSource Cts = new();
        // Unbounded type, but bytes in it never exceed the window: RecvAllowed rejects anything more.
        public readonly Channel<ReadOnlyMemory<byte>> Inbound = Channel.CreateUnbounded<ReadOnlyMemory<byte>>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    }
}
