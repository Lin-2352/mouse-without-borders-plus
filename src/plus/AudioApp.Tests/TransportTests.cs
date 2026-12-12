using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using MwbPlus.Audio;
using MwbPlus.Relay;
using Xunit;

namespace MwbPlus.AudioApp.Tests;

public class UdpTransportTests
{
    const string Key = "AbCdEfGh12345678";
    static readonly TimeSpan Retry = TimeSpan.FromMilliseconds(100), Timeout = TimeSpan.FromSeconds(10);

    static async Task<(UdpTransport a, UdpTransport b)> PairAsync()
    {
        var a = UdpTransport.Listen(0, IPAddress.Loopback);
        var b = UdpTransport.Connect(new IPEndPoint(IPAddress.Loopback, a.LocalPort));
        return (a, b);
    }

    static async Task<ReadOnlyMemory<byte>> NextAsync(IFrameTransport t, int ms = 3000)
    {
        using var cts = new CancellationTokenSource(ms);
        await foreach (var m in t.ReceiveAsync(cts.Token)) return m;
        throw new InvalidOperationException("closed");
    }

    [Fact]
    public async Task AudioFlowsBothWaysOverLoopback()
    {
        var (ta, tb) = await PairAsync();
        await using var _a = ta; await using var _b = tb;
        using var capA = new FakeCapture("capA"); using var capB = new FakeCapture("capB");
        using var sinkA = new FakeSink("outA"); using var sinkB = new FakeSink("outB");
        using var cts = new CancellationTokenSource();
        var ea = AudioPipeline.StartAsync(Key, ta, "Direct", () => ta.PeerActive(TimeSpan.FromSeconds(5)), capA, sinkA, null, Retry, Timeout, cts.Token);
        var eb = AudioPipeline.StartAsync(Key, tb, "Direct", () => tb.PeerActive(TimeSpan.FromSeconds(5)), capB, sinkB, null, Retry, Timeout, cts.Token);
        await using var a = await ea; await using var b = await eb;
        Assert.NotEqual(a.IsInitiator, b.IsInitiator);

        var pumps = Task.WhenAll(capA.PumpSineAsync(440, cts.Token), capB.PumpSineAsync(1000, cts.Token));
        await Wait.UntilAsync(() => sinkA.FrameCount >= 60 && sinkB.FrameCount >= 60, what: "frames in both directions");
        cts.Cancel(); await pumps;

        Assert.True(sinkB.ToneEnergy(440) > 0.8, $"B hears A: {sinkB.ToneEnergy(440):0.00}");
        Assert.True(sinkB.ToneEnergy(1000) < 0.05);
        Assert.True(sinkA.ToneEnergy(1000) > 0.8, $"A hears B: {sinkA.ToneEnergy(1000):0.00}");
        Assert.True(sinkA.ToneEnergy(440) < 0.05);
        var s = a.Snapshot();
        Assert.True(s.PeerPresent && s.Sent > 0 && s.Received > 0 && s.AuthFailures == 0);
        Assert.Contains("[Direct] peer=yes", StatusFormatter.Format(s));
    }

    [Fact]
    public async Task DatagramsFromOtherSourcesAreDropped()
    {
        var (a, b) = await PairAsync();
        await using var _a = a; await using var _b = b;
        using var spoofer = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var target = new IPEndPoint(IPAddress.Loopback, a.LocalPort);

        // Unlocked listener: garbage cannot claim the peer slot, a handshake from the real peer can.
        await spoofer.SendAsync(new byte[] { 1, 2, 3, 4 }, target);
        await Wait.UntilAsync(() => a.DroppedInvalid == 1, 3000, "garbage dropped");
        Assert.Null(a.Peer);

        await b.SendAsync(Handshake.Serialize(new byte[16]));
        Assert.Equal(Handshake.Size, (await NextAsync(a)).Length);
        Assert.Equal(b.LocalPort, a.Peer!.Port);

        // Locked: a spoofed valid handshake from another port is dropped and never delivered.
        await spoofer.SendAsync(Handshake.Serialize(Enumerable.Repeat((byte)9, 16).ToArray()), target);
        await Wait.UntilAsync(() => a.DroppedForeign == 1, 3000, "foreign datagram dropped");
        await b.SendAsync(new byte[] { 0xAB, 0xCD });
        var next = await NextAsync(a);
        Assert.Equal(new byte[] { 0xAB, 0xCD }, next.ToArray());   // the spoofed one never surfaced

        // Connect side also only trusts its configured peer.
        await spoofer.SendAsync(new byte[] { 7 }, new IPEndPoint(IPAddress.Loopback, b.LocalPort));
        await Wait.UntilAsync(() => b.DroppedForeign == 1, 3000, "foreign datagram dropped on connect side");
    }

    [Fact]
    public async Task OversizeDatagramsAreRejectedBothWays()
    {
        var (a, b) = await PairAsync();
        await using var _a = a; await using var _b = b;
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => b.SendAsync(new byte[UdpTransport.MaxDatagram + 1]));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => b.SendAsync(ReadOnlyMemory<byte>.Empty));
        await a.SendAsync(Handshake.Serialize(new byte[16]));        // listener has no peer yet: counted, not sent
        Assert.Equal(1, a.DroppedNoPeer);

        // A raw peer (same socket for every datagram) locks the listener, then sends an oversize datagram.
        using var raw = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var target = new IPEndPoint(IPAddress.Loopback, a.LocalPort);
        await raw.SendAsync(Handshake.Serialize(new byte[16]), target);
        await NextAsync(a);
        await raw.SendAsync(new byte[UdpTransport.MaxDatagram + 1], target);
        await Wait.UntilAsync(() => a.DroppedOversize == 1, 3000, "oversize datagram dropped");
        await raw.SendAsync(new byte[UdpTransport.MaxDatagram], target);   // the maximum itself is accepted
        Assert.Equal(UdpTransport.MaxDatagram, (await NextAsync(a)).Length);
    }

    [Fact]
    public async Task HandshakeSucceedsWhenPeerStartsLate()
    {
        var a = UdpTransport.Listen(0, IPAddress.Loopback);
        await using var _a = a;
        await using var b = UdpTransport.Connect(new IPEndPoint(IPAddress.Loopback, a.LocalPort));
        await using var la = new HandshakeLink(a, Retry, Timeout);
        await using var lb = new HandshakeLink(b, Retry, Timeout);
        var rb = lb.EstablishAsync(CancellationToken.None);          // B retries while A is not running its side yet
        await Task.Delay(500);
        Assert.False(rb.IsCompleted);
        var ra = await la.EstablishAsync(CancellationToken.None);
        var rbDone = await rb;
        Assert.Equal(ra.PeerSalt, rbDone.LocalSalt);
        Assert.NotEqual(ra.IsInitiator, rbDone.IsInitiator);
    }

    [Fact]
    public async Task HandshakeRepliesDoNotPingPongAfterCompletion()
    {
        var (ta, tb) = await PairAsync();
        await using var ca = new CountingTransport(ta); await using var cb = new CountingTransport(tb);
        await using var la = new HandshakeLink(ca, Retry, Timeout);
        await using var lb = new HandshakeLink(cb, Retry, Timeout);
        await Task.WhenAll(la.EstablishAsync(CancellationToken.None), lb.EstablishAsync(CancellationToken.None));
        int before = ca.Sent + cb.Sent;
        await Task.Delay(1000);   // 10 retry intervals; a reply-to-every-hello loop would send thousands here (and trip the relay's rate limit)
        Assert.True(ca.Sent + cb.Sent - before <= 4, $"hellos after completion: {ca.Sent + cb.Sent - before}");
    }

    sealed class CountingTransport(IFrameTransport inner) : IFrameTransport
    {
        public int Sent;
        public RelayState State => inner.State;
        public event Action<RelayState>? StateChanged { add => inner.StateChanged += value; remove => inner.StateChanged -= value; }
        public Task SendAsync(ReadOnlyMemory<byte> frame, CancellationToken ct = default) { Interlocked.Increment(ref Sent); return inner.SendAsync(frame, ct); }
        public IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken ct = default) => inner.ReceiveAsync(ct);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task HandshakeTimeoutIsReportedClearly()
    {
        await using var dead = UdpTransport.Connect(new IPEndPoint(IPAddress.Loopback, 9)); // nobody listens
        var ex = await Assert.ThrowsAsync<HandshakeException>(() =>
            AudioPipeline.StartAsync(Key, dead, "Direct", () => false, null, null, null, TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(400), CancellationToken.None));
        Assert.Contains("no handshake answer", ex.Message);
    }

    [Fact]
    public async Task WrongKeyIsSurfacedAsAuthenticationFailureAndNothingPlays()
    {
        var (ta, tb) = await PairAsync();
        await using var _a = ta; await using var _b = tb;
        using var capA = new FakeCapture("capA"); using var sinkB = new FakeSink("outB");
        using var cts = new CancellationTokenSource();
        var ea = AudioPipeline.StartAsync(Key, ta, "Direct", () => true, capA, null, null, Retry, Timeout, cts.Token);
        var eb = AudioPipeline.StartAsync("ZZZZZZZZZZZZZZZZ", tb, "Direct", () => true, null, sinkB, null, Retry, Timeout, cts.Token);
        await using var a = await ea; await using var b = await eb;   // handshake carries no key, so it still completes
        var pump = capA.PumpSineAsync(440, cts.Token);
        await Wait.UntilAsync(() => b.Snapshot().AuthFailures >= 5, what: "auth failures");
        cts.Cancel(); await pump;
        Assert.Equal(0, sinkB.FrameCount);
        Assert.Contains("AUTH-FAIL=", StatusFormatter.Format(b.Snapshot()));
    }

    [Fact]
    public async Task EchoGuardRefusesBeforeAnyNetworkTraffic()
    {
        await using var t = UdpTransport.Connect(new IPEndPoint(IPAddress.Loopback, 9));
        using var cap = new FakeCapture("same"); using var sink = new FakeSink("SAME");
        var ex = await Assert.ThrowsAsync<AudioSessionException>(() =>
            AudioPipeline.StartAsync(Key, t, "Direct", () => false, cap, sink, null, Retry, Timeout, CancellationToken.None));
        Assert.Contains("echo guard", ex.Message);
    }

    [Fact]
    public void StatusLineShowsAllFields()
    {
        var line = StatusFormatter.Format(new("Relay", false, 10, 8, 20, 2, 12.5, 0, 3, 0));
        Assert.Equal("[Relay] peer=no sent=10 recv=8 jitter=20ms underruns=2 loss=12.5% send-errors=3", line);
    }
}

public class RelayLoopbackTests
{
    const string Key = "AbCdEfGh12345678";

    [Fact]
    public async Task AudioFlowsBothWaysThroughInProcessRelay()
    {
        await using var app = RelayApp.Build(["--urls", "http://127.0.0.1:0"], b => b.Logging.ClearProviders());
        await app.StartAsync();
        var url = new Uri($"ws://127.0.0.1:{new Uri(app.Urls.First()).Port}/relay");
        var room = RoomId.Derive(System.Text.Encoding.UTF8.GetBytes(Key));
        await using var ra = new RelayClient(url, room, allowInsecure: true);
        await using var rb = new RelayClient(url, room, allowInsecure: true);
        ra.Start(); rb.Start();

        using var capA = new FakeCapture("capA"); using var capB = new FakeCapture("capB");
        using var sinkA = new FakeSink("outA"); using var sinkB = new FakeSink("outB");
        using var cts = new CancellationTokenSource();
        var retry = TimeSpan.FromMilliseconds(100); var timeout = TimeSpan.FromSeconds(15);
        var ea = AudioPipeline.StartAsync(Key, ra, "Relay", () => ra.State == RelayState.PeerPresent, capA, sinkA, null, retry, timeout, cts.Token);
        var eb = AudioPipeline.StartAsync(Key, rb, "Relay", () => rb.State == RelayState.PeerPresent, capB, sinkB, null, retry, timeout, cts.Token);
        await using var a = await ea; await using var b = await eb;

        var pumps = Task.WhenAll(capA.PumpSineAsync(440, cts.Token), capB.PumpSineAsync(1000, cts.Token));
        await Wait.UntilAsync(() => sinkA.FrameCount >= 60 && sinkB.FrameCount >= 60, 10000, "relay frames both ways");
        cts.Cancel(); await pumps;

        Assert.True(sinkB.ToneEnergy(440) > 0.8, $"{sinkB.ToneEnergy(440):0.00}");
        Assert.True(sinkA.ToneEnergy(1000) > 0.8, $"{sinkA.ToneEnergy(1000):0.00}");
        Assert.True(a.Snapshot().PeerPresent);
        Assert.Equal(0, a.Snapshot().AuthFailures + b.Snapshot().AuthFailures);
    }
}
