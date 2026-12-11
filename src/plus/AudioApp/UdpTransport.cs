using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using MwbPlus.Audio;
using MwbPlus.Relay;

namespace MwbPlus.AudioApp;

/// <summary>Direct UDP link between two peers as an <see cref="IFrameTransport"/> (same interface the relay client implements).
/// Listen mode locks onto the source of the first valid handshake datagram; connect mode talks to a fixed endpoint.
/// After that, datagrams from any other source address, empty, or larger than <see cref="MaxDatagram"/> are dropped and counted.
/// Shortcut: no peer keepalive here (the handshake layer and the audio flow show liveness); a spoofed first handshake in
/// listen mode can claim the lock, which only denies service because the audio is authenticated.</summary>
public sealed class UdpTransport : IFrameTransport
{
    public const int MaxDatagram = AudioFrame.HeaderSize + AudioFrame.MaxPayload;
    readonly Socket _sock;
    readonly Channel<ReadOnlyMemory<byte>> _inbox = Channel.CreateBounded<ReadOnlyMemory<byte>>(new BoundedChannelOptions(1024) { FullMode = BoundedChannelFullMode.DropOldest });
    readonly CancellationTokenSource _cts = new();
    readonly object _gate = new();
    readonly bool _fixedPeer;
    IPEndPoint? _peer;
    Task? _loop;
    RelayState _state = RelayState.Connected;
    long _lastRxTicks;
    int _disposed;

    public int DroppedForeign, DroppedOversize, DroppedInvalid, DroppedNoPeer;

    UdpTransport(Socket sock, IPEndPoint? peer)
    {
        _sock = sock; _peer = peer; _fixedPeer = peer != null;
        // Windows reports ICMP "port unreachable" from a not-yet-listening peer as a receive error; we want to keep waiting.
        _sock.IOControl((IOControlCode)(-1744830452), [0, 0, 0, 0], null);
        _loop = Task.Run(ReceiveLoopAsync);
    }

    public static UdpTransport Listen(int port, IPAddress? bind = null)
    {
        var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try { s.Bind(new IPEndPoint(bind ?? IPAddress.Any, port)); }
        catch { s.Dispose(); throw; }
        return new UdpTransport(s, null);
    }

    public static UdpTransport Connect(IPEndPoint peer, IPEndPoint? local = null)
    {
        var s = new Socket(peer.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        try { s.Bind(local ?? new IPEndPoint(peer.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0)); }
        catch { s.Dispose(); throw; }
        return new UdpTransport(s, peer);
    }

    public static async Task<UdpTransport> ConnectAsync(string host, int port, CancellationToken ct = default)
    {
        var addrs = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
        var addr = addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                   ?? addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetworkV6)
                   ?? throw new SocketException((int)SocketError.HostNotFound);
        return Connect(new IPEndPoint(addr, port));
    }

    public int LocalPort => ((IPEndPoint)_sock.LocalEndPoint!).Port;
    public IPEndPoint? Peer { get { lock (_gate) return _peer; } }

    public RelayState State { get { lock (_gate) return _state; } }
    public event Action<RelayState>? StateChanged;
    /// <summary>Raised for socket-level problems that are not plain drops.</summary>
    public event Action<string>? Diagnostic;

    /// <summary>True when an accepted datagram arrived within <paramref name="window"/>.</summary>
    public bool PeerActive(TimeSpan window)
    {
        long t = Interlocked.Read(ref _lastRxTicks);
        return t != 0 && Environment.TickCount64 - t <= window.TotalMilliseconds;
    }

    public async Task SendAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken = default)
    {
        if (frame.Length is 0 or > MaxDatagram) throw new ArgumentOutOfRangeException(nameof(frame), $"Datagram must be 1..{MaxDatagram} bytes.");
        var peer = Peer;
        if (peer is null) { Interlocked.Increment(ref DroppedNoPeer); return; } // listen mode, nobody has spoken yet: nothing to address
        await _sock.SendToAsync(frame, SocketFlags.None, peer, cancellationToken).ConfigureAwait(false);
    }

    public IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken cancellationToken = default)
        => _inbox.Reader.ReadAllAsync(cancellationToken);

    async Task ReceiveLoopAsync()
    {
        var buf = new byte[MaxDatagram + 1]; // one spare byte so an oversize datagram is detectable
        EndPoint any = new IPEndPoint(_sock.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                SocketReceiveFromResult r;
                try { r = await _sock.ReceiveFromAsync(buf, SocketFlags.None, any, _cts.Token).ConfigureAwait(false); }
                catch (SocketException e) when (e.SocketErrorCode is SocketError.MessageSize) { Interlocked.Increment(ref DroppedOversize); continue; }
                catch (SocketException e) when (e.SocketErrorCode is SocketError.ConnectionReset) { continue; }
                Accept((IPEndPoint)r.RemoteEndPoint, buf.AsSpan(0, r.ReceivedBytes));
            }
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (_cts.IsCancellationRequested) { }
        catch (SocketException e)
        {
            Diagnostic?.Invoke($"udp receive failed: {e.Message}");
            _inbox.Writer.TryComplete(e);
            return;
        }
        _inbox.Writer.TryComplete();
    }

    void Accept(IPEndPoint from, ReadOnlySpan<byte> data)
    {
        if (data.Length == 0) { Interlocked.Increment(ref DroppedInvalid); return; }
        if (data.Length > MaxDatagram) { Interlocked.Increment(ref DroppedOversize); return; }
        bool first = false;
        lock (_gate)
        {
            if (_peer is null)
            {
                // Unlocked listener: only a well-formed handshake may claim the peer slot.
                if (!Handshake.TryParse(data, out _)) { Interlocked.Increment(ref DroppedInvalid); return; }
                _peer = new IPEndPoint(from.Address, from.Port);
            }
            else if (!from.Address.Equals(_peer.Address) || from.Port != _peer.Port) { Interlocked.Increment(ref DroppedForeign); return; }
            if (_state != RelayState.PeerPresent) { _state = RelayState.PeerPresent; first = true; }
        }
        Interlocked.Exchange(ref _lastRxTicks, Math.Max(1, Environment.TickCount64));
        _inbox.Writer.TryWrite(data.ToArray());
        if (first) StateChanged?.Invoke(RelayState.PeerPresent);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _cts.Cancel();
        _sock.Dispose();
        if (_loop is not null) await _loop.ConfigureAwait(false);
        _inbox.Writer.TryComplete();
        _cts.Dispose();
    }
}
