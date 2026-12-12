using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;
using MwbPlus.AudioApp;
using MwbPlus.Relay;

namespace MwbPlus.Tunnel;

/// <summary>Listens on the local ports and runs one tunnel session at a time over the relay: wait for the peer, handshake,
/// carry streams until the peer goes away (or restarts, or a fault), close every stream, repeat.</summary>
public sealed class TunnelHost(TunnelOptions options, IFrameTransport transport, Action<string> log, TimeProvider? time = null)
{
    static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(50), AfterFault = TimeSpan.FromSeconds(2), NoPeerHintAfter = TimeSpan.FromSeconds(30);
    volatile TunnelSession? _session;
    int _endedAuthFailures;
    readonly TimeProvider _time = time ?? TimeProvider.System;
    long _noPeerSince = (time ?? TimeProvider.System).GetTimestamp(); // reset whenever a peer is present

    public TunnelSession? Session => _session;
    public int TotalAuthFailures => Volatile.Read(ref _endedAuthFailures) + (_session?.AuthFailures ?? 0);

    /// <summary>Room for this tunnel. Domain-separated so the tunnel and mwbplus-audio never share a two-seat relay room,
    /// even if someone gives both the same key.</summary>
    public static string RoomFor(string key) => RoomId.Derive(Encoding.UTF8.GetBytes("mwbplus-tunnel-v1\n" + key));

    public string Status()
    {
        var st = transport.State;
        var s = _session;
        if (st == RelayState.PeerPresent) Volatile.Write(ref _noPeerSince, _time.GetTimestamp());
        var line = $"[tunnel] relay={st} peer={(st == RelayState.PeerPresent ? "yes" : "no")} session={(s == null ? "down" : s.Verified ? "up" : "verifying")}";
        if (s != null) line += $" streams={s.ActiveStreams} opened={s.StreamsOpened} refused={s.Refused} sent={s.BytesSent}B recv={s.BytesReceived}B";
        if (st == RelayState.Connected) line += " (waiting for the other tunnel: same key and relay URL on both PCs?)";
        if (st != RelayState.PeerPresent && _time.GetElapsedTime(Volatile.Read(ref _noPeerSince)) >= NoPeerHintAfter)
            line += " no peer yet: check that both sides use the same key and relay URL";
        if (TotalAuthFailures > 0) line += $" AUTH-FAIL={TotalAuthFailures} (different key on the two sides?)";
        if (s is { BadFrames: > 0 }) line += $" bad-frames={s.BadFrames}";
        return line;
    }

    /// <summary>Runs until cancelled. Throws SocketException if a listen port cannot be bound.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        transport.StateChanged += OnState;
        var listeners = new List<(TcpListener L, int Port)>();
        var accepts = new List<Task>();
        try
        {
            foreach (var p in options.Ports)
            {
                var l = new TcpListener(options.ListenAddress, p);
                l.Start();
                listeners.Add((l, p));
            }
            log($"listening on {options.ListenAddress} ports {string.Join(",", options.Ports)}; peer streams dial {options.DialAddress}");
            foreach (var (l, p) in listeners) accepts.Add(AcceptLoopAsync(l, p, ct));
            await SessionLoopAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            transport.StateChanged -= OnState;
            foreach (var (l, _) in listeners) l.Stop();
            await Task.WhenAll(accepts).ConfigureAwait(false);
        }
    }

    void OnState(RelayState s) => log($"relay: {s}");

    async Task AcceptLoopAsync(TcpListener l, int port, CancellationToken ct)
    {
        while (true)
        {
            Socket sock;
            try { sock = await l.AcceptSocketAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (ObjectDisposedException) when (ct.IsCancellationRequested) { return; }
            catch (SocketException e)
            {
                log($"accept on port {port} failed: {e.SocketErrorCode}");
                if (ct.IsCancellationRequested) return;
                continue;
            }
            sock.NoDelay = true;
            var s = _session;
            if (s is not { Verified: true, Faulted: false })
            {
                log($"refused a local connection on port {port}: no confirmed peer session ({Status()})");
                sock.Close(0);
            }
            else if (!s.TryOpenLocal(sock, port)) sock.Close(0);
        }
    }

    async Task SessionLoopAsync(CancellationToken ct)
    {
        while (true)
        {
            while (transport.State != RelayState.PeerPresent) await Task.Delay(Poll, ct).ConfigureAwait(false);
            // Bounded by the peer's credit windows plus its pacing; filled before the session exists so no frame sent right
            // after the handshake is lost.
            var inbox = Channel.CreateUnbounded<ReadOnlyMemory<byte>>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
            await using var link = new HandshakeLink(transport, options.HandshakeRetry, options.HandshakeTimeout);
            link.PacketReceived += p => inbox.Writer.TryWrite(p);
            link.Diagnostic += m => log($"handshake: {m}");
            log("peer present; handshaking");
            HandshakeResult hs;
            try { hs = await link.EstablishAsync(ct).ConfigureAwait(false); }
            catch (HandshakeException e) { log($"handshake failed: {e.Message}"); continue; }

            string reason;
            var session = new TunnelSession(options, hs, transport.SendAsync, log);
            await using (session.ConfigureAwait(false))
            {
                var pump = Task.Run(async () =>
                {
                    await foreach (var p in inbox.Reader.ReadAllAsync(CancellationToken.None).ConfigureAwait(false)) session.Process(p);
                }, CancellationToken.None);
                _session = session;
                log($"session up ({(hs.IsInitiator ? "initiator" : "responder")}); confirming key");
                reason = await WatchAsync(link, session, ct).ConfigureAwait(false);
                _session = null;
                Interlocked.Add(ref _endedAuthFailures, session.AuthFailures);
                inbox.Writer.TryComplete();
                await pump.ConfigureAwait(false);
            }
            log($"session closed: {reason}; all streams closed");
            ct.ThrowIfCancellationRequested();
            if (session.Faulted) await Task.Delay(AfterFault, ct).ConfigureAwait(false); // don't spin on a persistent fault (e.g. wrong key)
        }
    }

    async Task<string> WatchAsync(HandshakeLink link, TunnelSession session, CancellationToken ct)
    {
        while (true)
        {
            if (ct.IsCancellationRequested) return "stopping";
            if (transport.State != RelayState.PeerPresent) return $"peer gone (relay {transport.State})";
            if (link.PeerRestarts > 0) return "peer restarted its session";
            if (session.FaultReason is { } f) return f;
            try { await Task.Delay(Poll, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return "stopping"; }
        }
    }
}
