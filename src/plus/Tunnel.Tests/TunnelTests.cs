using System.Net;
using System.Net.Sockets;
using MwbPlus.Relay;
using Xunit;

namespace MwbPlus.Tunnel.Tests;

/// <summary>Two tunnels in one process: A listens on 127.0.0.2, B on 127.0.0.3; both dial 127.0.0.1 where the echo servers run.</summary>
public class TunnelTests
{
    const string A = "127.0.0.2", B = "127.0.0.3";

    [Fact]
    public async Task OneMegabyteEchoesByteExactBothDirectionsOnBothPorts()
    {
        using var e1 = new EchoServer(); using var e2 = new EchoServer();
        int[] ports = [e1.Port, e2.Port];
        await using var rig = await Rig.StartAsync();
        var (a, _) = rig.Host(Rig.Options(A, ports));
        var (b, _) = rig.Host(Rig.Options(B, ports));
        await Rig.BothReadyAsync(a, b);

        var d1 = Net.Random(1 << 20, 1); var d2 = Net.Random(1 << 20, 2);
        using var c1 = await Net.ConnectAsync(A, e1.Port);   // A -> relay -> B -> echo1
        using var c2 = await Net.ConnectAsync(B, e2.Port);   // B -> relay -> A -> echo2
        var r = await Task.WhenAll(Net.EchoAsync(c1, d1), Net.EchoAsync(c2, d2)).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(d1, r[0]);
        Assert.Equal(d2, r[1]);
        Assert.Equal(0, a.Session!.AuthFailures + b.Session!.AuthFailures + a.Session.BadFrames + b.Session.BadFrames);
        await Wait.UntilAsync(() => a.Session.ActiveStreams == 0 && b.Session.ActiveStreams == 0, 5000, "streams released after close");
    }

    [Fact]
    public async Task CoexistsWithMwbStyleDualModeListenersInEitherStartOrder()
    {
        // MWB listens via TcpListener.Create(port) (TcpServer.cs): dual-mode [::]:port. The tunnel binds 127.0.0.2/.3 on the same ports.
        using var mwb1 = new EchoServer(mwbStyle: true);            // MWB started before the tunnels
        int p2;
        using (var probe = new TcpListener(IPAddress.Loopback, 0)) { probe.Start(); p2 = ((IPEndPoint)probe.LocalEndpoint).Port; }
        int[] ports = [mwb1.Port, p2];
        await using var rig = await Rig.StartAsync();
        var (a, _) = rig.Host(Rig.Options(A, ports));
        var (b, _) = rig.Host(Rig.Options(B, ports));
        await Rig.BothReadyAsync(a, b);
        using var mwb2 = new EchoServer(mwbStyle: true, port: p2);  // MWB started after the tunnels

        using var c1 = await Net.ConnectAsync(A, mwb1.Port);
        using var c2 = await Net.ConnectAsync(B, p2);
        var r = await Task.WhenAll(Net.EchoAsync(c1, Net.Ascii("first")), Net.EchoAsync(c2, Net.Ascii("second"))).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(Net.Ascii("first"), r[0]);
        Assert.Equal(Net.Ascii("second"), r[1]);
        Assert.Equal((1, 1), (mwb1.Accepted, mwb2.Accepted));
        Assert.Equal((2, 2), (a.Session!.StreamsOpened, b.Session!.StreamsOpened)); // one local + one peer stream each: the clients went through the tunnels, not straight to "MWB"
    }

    [Fact]
    public async Task TwoConcurrentStreamsInterleaveWithoutMixing()
    {
        using var e = new EchoServer();
        await using var rig = await Rig.StartAsync();
        var (a, _) = rig.Host(Rig.Options(A, [e.Port]));
        var (b, _) = rig.Host(Rig.Options(B, [e.Port]));
        await Rig.BothReadyAsync(a, b);

        using var s1 = await Net.ConnectAsync(A, e.Port);
        using var s2 = await Net.ConnectAsync(A, e.Port);
        var ns1 = new NetworkStream(s1, false); var ns2 = new NetworkStream(s2, false);
        for (int i = 0; i < 50; i++)
        {
            await ns1.WriteAsync(Net.Ascii($"one-{i};"));
            await ns2.WriteAsync(Net.Ascii($"two-{i};"));
        }
        s1.Shutdown(SocketShutdown.Send); s2.Shutdown(SocketShutdown.Send);
        var got = await Task.WhenAll(Net.ReadToEndAsync(s1), Net.ReadToEndAsync(s2)).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(string.Concat(Enumerable.Range(0, 50).Select(i => $"one-{i};")), System.Text.Encoding.ASCII.GetString(got[0]));
        Assert.Equal(string.Concat(Enumerable.Range(0, 50).Select(i => $"two-{i};")), System.Text.Encoding.ASCII.GetString(got[1]));
        Assert.Equal(2, e.Accepted);
    }

    [Fact]
    public async Task CloseFromEitherEndPropagates()
    {
        using var e = new EchoServer();
        using var closer = new TcpListener(IPAddress.Loopback, 0);   // accepts, writes "bye", closes at once
        closer.Start();
        int closerPort = ((IPEndPoint)closer.LocalEndpoint).Port;
        await using var rig = await Rig.StartAsync();
        var (a, _) = rig.Host(Rig.Options(A, [e.Port, closerPort]));
        var (b, _) = rig.Host(Rig.Options(B, [e.Port, closerPort]));
        await Rig.BothReadyAsync(a, b);

        // Client half-closes first: the echo server sees EOF, echoes, closes; the client then sees EOF.
        using var c = await Net.ConnectAsync(A, e.Port);
        Assert.Equal(Net.Ascii("hello"), await Net.EchoAsync(c, Net.Ascii("hello")).WaitAsync(TimeSpan.FromSeconds(10)));

        // Server closes first: the client gets the data and then EOF, and can still close its own side.
        using var c2 = await Net.ConnectAsync(B, closerPort);
        using (var srv = await closer.AcceptSocketAsync().WaitAsync(TimeSpan.FromSeconds(10)))
        {
            await srv.SendAsync(Net.Ascii("bye"));
            srv.Shutdown(SocketShutdown.Both);
        }
        Assert.Equal(Net.Ascii("bye"), await Net.ReadToEndAsync(c2).WaitAsync(TimeSpan.FromSeconds(10)));
        c2.Shutdown(SocketShutdown.Send);
        await Wait.UntilAsync(() => a.Session!.ActiveStreams == 0 && b.Session!.ActiveStreams == 0, 5000, "both stream tables empty");
    }

    [Fact]
    public async Task WrongKeyInSameRoomGivesNoDataPathAndReportsAuthFailure()
    {
        using var e = new EchoServer();
        await using var rig = await Rig.StartAsync();
        var room = TunnelHost.RoomFor(Rig.Key);  // force both into one room so the crypto check, not the room id, is what fails
        var (a, _) = rig.Host(Rig.Options(A, [e.Port]), room);
        var (b, _) = rig.Host(Rig.Options(B, [e.Port], key: "ZZZZZZZZZZZZZZZZ"), room);
        await Wait.UntilAsync(() => a.TotalAuthFailures > 0 && b.TotalAuthFailures > 0, 15000, "auth failures on both sides");
        Assert.Contains("AUTH-FAIL", a.Status());

        using var c = await Net.ConnectAsync(A, e.Port);
        try { await c.SendAsync(Net.Ascii("secret")); }
        catch (SocketException) { } // the refusal may already have reset the connection: that is the expected outcome
        Assert.True(await Net.ClosedWithinAsync(c, 5000));
        Assert.Equal(0, e.Accepted);
        Assert.False(a.Session is { Verified: true });

        // Different keys also derive different rooms, so real deployments never even meet.
        Assert.NotEqual(TunnelHost.RoomFor(Rig.Key), TunnelHost.RoomFor("ZZZZZZZZZZZZZZZZ"));
        Assert.NotEqual(TunnelHost.RoomFor(Rig.Key), RoomId.Derive(System.Text.Encoding.UTF8.GetBytes(Rig.Key))); // not the audio app's room
    }

    [Fact]
    public async Task PeerVanishingClosesStreamsAndReportsStatus()
    {
        using var e = new EchoServer();
        await using var rig = await Rig.StartAsync();
        var (a, _) = rig.Host(Rig.Options(A, [e.Port]));
        var (b, rb) = rig.Host(Rig.Options(B, [e.Port]));
        await Rig.BothReadyAsync(a, b);
        using var c = await Net.ConnectAsync(A, e.Port);
        await c.SendAsync(Net.Ascii("x"));
        await Wait.UntilAsync(() => e.Accepted == 1, 5000, "stream reached echo");

        await rb.DisposeAsync();                 // B's relay connection goes away (process gone / network lost)
        Assert.True(await Net.ClosedWithinAsync(c, 5000), "client stream not closed after peer vanished");
        await Wait.UntilAsync(() => a.Session is null, 5000, "session torn down");
        Assert.Contains("peer=no", a.Status());
        Assert.Contains(rig.Log, l => l.Contains("peer gone"));
    }

    [Fact]
    public async Task DialRefusalClosesTheStream()
    {
        int dead;
        using (var probe = new TcpListener(IPAddress.Loopback, 0)) { probe.Start(); dead = ((IPEndPoint)probe.LocalEndpoint).Port; }
        await using var rig = await Rig.StartAsync();
        var (a, _) = rig.Host(Rig.Options(A, [dead]));
        var (b, _) = rig.Host(Rig.Options(B, [dead]));
        await Rig.BothReadyAsync(a, b);
        using var c = await Net.ConnectAsync(A, dead);           // nothing listens on 127.0.0.1:dead at B ("MWB not running")
        Assert.True(await Net.ClosedWithinAsync(c, 8000));
        await Wait.UntilAsync(() => a.Session!.ActiveStreams == 0 && b.Session!.ActiveStreams == 0, 5000, "stream released");
        Assert.Contains(rig.Log, l => l.Contains("dial") && l.Contains("failed"));
    }

    [Fact]
    public async Task StreamLimitIsEnforcedLocallyAndOnThePeer()
    {
        using var e = new EchoServer();
        await using var rig = await Rig.StartAsync();
        var (a, _) = rig.Host(Rig.Options(A, [e.Port], maxStreams: 2));
        var (b, _) = rig.Host(Rig.Options(B, [e.Port], maxStreams: 1));
        await Rig.BothReadyAsync(a, b);

        using var s1 = await Net.ConnectAsync(A, e.Port);
        Assert.Equal(Net.Ascii("1"), await RoundTrip(s1, "1"));
        using var s2 = await Net.ConnectAsync(A, e.Port);        // A allows 2, but B allows only 1: B refuses
        Assert.True(await Net.ClosedWithinAsync(s2, 5000));
        await Wait.UntilAsync(() => a.Session!.ActiveStreams == 1, 5000, "refused stream released");
        Assert.Contains(rig.Log, l => l.StartsWith(B) && l.Contains("stream limit"));

        using var s3 = await Net.ConnectAsync(A, e.Port);        // still allowed locally (1 active); refused by B again
        Assert.True(await Net.ClosedWithinAsync(s3, 5000));
        Assert.Equal(Net.Ascii("2"), await RoundTrip(s1, "2"));  // the first stream is unaffected
        Assert.Equal(1, e.Accepted);
        Assert.True(a.Session!.Refused + b.Session!.Refused >= 2);
    }

    [Fact]
    public async Task LocalStreamLimitRefusesExtraConnections()
    {
        using var e = new EchoServer();
        await using var rig = await Rig.StartAsync();
        var (a, _) = rig.Host(Rig.Options(A, [e.Port], maxStreams: 1));
        var (b, _) = rig.Host(Rig.Options(B, [e.Port]));
        await Rig.BothReadyAsync(a, b);
        using var s1 = await Net.ConnectAsync(A, e.Port);
        Assert.Equal(Net.Ascii("1"), await RoundTrip(s1, "1"));
        using var s2 = await Net.ConnectAsync(A, e.Port);
        Assert.True(await Net.ClosedWithinAsync(s2, 5000));
        Assert.Contains(rig.Log, l => l.StartsWith(A) && l.Contains("stream limit"));
        Assert.Equal(1, e.Accepted);
    }

    static async Task<byte[]> RoundTrip(Socket s, string text)
    {
        await s.SendAsync(Net.Ascii(text));
        var buf = new byte[text.Length];
        int got = 0;
        using var cts = new CancellationTokenSource(10000);
        while (got < buf.Length) got += await s.ReceiveAsync(buf.AsMemory(got), SocketFlags.None, cts.Token);
        return buf;
    }

    [Fact]
    public async Task InputFramesStayFastWhileAMegabyteOfClipboardIsInFlightAndTheClipboardCompletes()
    {
        using var clip = new EchoServer(); using var input = new EchoServer();
        int[] ports = [clip.Port, input.Port];
        await using var rig = await Rig.StartAsync();
        // 200 frames/s, so the credit window of clipboard frames in the queue would otherwise delay an input frame by hundreds of ms.
        var (a, _) = rig.Host(Rig.Options(A, ports) with { SendRatePerSecond = 200, SendBurst = 5, PriorityPort = input.Port });
        var (b, _) = rig.Host(Rig.Options(B, ports) with { SendRatePerSecond = 200, SendBurst = 5, PriorityPort = input.Port });
        await Rig.BothReadyAsync(a, b);

        var data = Net.Random(1 << 20, 7);
        using var c1 = await Net.ConnectAsync(A, clip.Port);
        using var c2 = await Net.ConnectAsync(A, input.Port);
        var transfer = Net.EchoAsync(c1, data);
        await Wait.UntilAsync(() => a.Session!.BytesSent > 100_000, 10000, "clipboard transfer under way");
        var rtts = new List<double>();
        var buf = new byte[1];
        while (!transfer.IsCompleted && rtts.Count < 15)
        {
            var t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            await c2.SendAsync(new byte[] { 1 });
            Assert.Equal(1, await c2.ReceiveAsync(buf).WaitAsync(TimeSpan.FromSeconds(5)));
            rtts.Add(System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
            await Task.Delay(50);
        }
        Assert.True(rtts.Count >= 5, "clipboard transfer ended before enough input samples");
        Assert.True(rtts.Max() < 150, $"input round trip max {rtts.Max():F0} ms: {string.Join(",", rtts.Select(r => (int)r))}");
        Assert.Equal(data, await transfer.WaitAsync(TimeSpan.FromSeconds(60))); // not starved
    }

    sealed class ManualClock : TimeProvider
    {
        DateTimeOffset _now = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _now.Ticks;
        public void Advance(TimeSpan t) => _now += t;
    }

    [Fact]
    public async Task StatusAddsKeyAndRelayHintOnlyAfterThirtySecondsWithoutPeer()
    {
        var clock = new ManualClock();
        await using var rig = await Rig.StartAsync();
        var (a, _) = rig.Host(Rig.Options(A, [15100]), time: clock);
        await Wait.UntilAsync(() => a.Status().Contains("relay=Connected"), 5000, "relay connected");
        clock.Advance(TimeSpan.FromSeconds(29));
        Assert.DoesNotContain("no peer yet", a.Status());
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Contains("no peer yet: check that both sides use the same key and relay URL", a.Status());
    }
}
