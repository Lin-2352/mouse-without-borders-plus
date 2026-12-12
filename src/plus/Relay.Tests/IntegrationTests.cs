using System.Net;
using System.Net.WebSockets;
using System.Text;
using MwbPlus.Relay;
using Xunit;

namespace MwbPlus.Relay.Tests;

public class IntegrationTests
{
    static readonly TimeSpan T = TimeSpan.FromSeconds(10);
    static string NewRoom() => RoomId.Derive(Guid.NewGuid().ToByteArray());

    static RelayClient NewClient(TestServer s, string room) => new(s.Url, room, allowInsecure: true,
        options: new RelayClientOptions { InitialBackoff = TimeSpan.FromMilliseconds(50), MaxBackoff = TimeSpan.FromMilliseconds(200) });

    static async Task WaitState(RelayClient c, RelayState state)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void H(RelayState s) { if (s == state) tcs.TrySetResult(); }
        c.StateChanged += H;
        try { if (c.State == state) return; await tcs.Task.WaitAsync(T); }
        finally { c.StateChanged -= H; }
    }

    static async Task<byte[]> Next(IAsyncEnumerator<ReadOnlyMemory<byte>> e)
    {
        using var cts = new CancellationTokenSource(T);
        Assert.True(await e.MoveNextAsync().AsTask().WaitAsync(T));
        return e.Current.ToArray();
    }

    static async Task<WebSocketCloseStatus?> ReadUntilClose(ClientWebSocket ws)
    {
        var buf = new byte[1024];
        using var cts = new CancellationTokenSource(T);
        while (true)
        {
            var r = await ws.ReceiveAsync(buf, cts.Token);
            if (r.MessageType == WebSocketMessageType.Close) return r.CloseStatus;
        }
    }

    [Theory]
    [ServerKinds]
    public async Task TwoClients_ExchangeFramesBothWays_AndSeePeerStatus(ServerKind kind)
    {
        await using var s = await TestServer.StartAsync(kind);
        var room = NewRoom();
        await using var a = NewClient(s, room);
        await using var b = NewClient(s, room);
        a.Start();
        await WaitState(a, RelayState.Connected);
        b.Start();
        await WaitState(a, RelayState.PeerPresent);
        await WaitState(b, RelayState.PeerPresent);

        await using var ea = a.ReceiveAsync().GetAsyncEnumerator();
        await using var eb = b.ReceiveAsync().GetAsyncEnumerator();
        await a.SendAsync(new byte[] { 1, 2, 3 });
        Assert.Equal(new byte[] { 1, 2, 3 }, await Next(eb));
        await b.SendAsync(new byte[] { 9, 8 });
        Assert.Equal(new byte[] { 9, 8 }, await Next(ea));

        await b.DisposeAsync();
        await WaitState(a, RelayState.Connected); // peer left
    }

    [Theory]
    [ServerKinds]
    public async Task ThirdPeer_IsRejected_AndFirstTwoKeepWorking(ServerKind kind)
    {
        await using var s = await TestServer.StartAsync(kind);
        var room = NewRoom();
        using var a = await s.ConnectRawAsync(room);
        using var b = await s.ConnectRawAsync(room);
        var ex = await Assert.ThrowsAsync<WebSocketException>(() => s.ConnectRawAsync(room));
        Assert.Contains("409", ex.Message + ex.InnerException?.Message);

        await a.SendAsync(new byte[] { 7 }, WebSocketMessageType.Binary, true, CancellationToken.None);
        var buf = new byte[16];
        WebSocketReceiveResult r;
        do { r = await b.ReceiveAsync(buf, CancellationToken.None); } while (r.MessageType == WebSocketMessageType.Text); // skip join notice
        Assert.Equal(1, r.Count); Assert.Equal(7, buf[0]);
    }

    [Theory]
    [InlineData("short", ServerKind.InProc)]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA+", ServerKind.InProc)]
    [InlineData("short", ServerKind.Rust)]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA+", ServerKind.Rust)]
    public async Task InvalidRoomId_IsRejected(string room, ServerKind kind)
    {
        await using var s = await TestServer.StartAsync(kind);
        var ex = await Assert.ThrowsAsync<WebSocketException>(() => s.ConnectRawAsync(room));
        Assert.Contains("400", ex.Message + ex.InnerException?.Message);
    }

    [Theory]
    [ServerKinds]
    public async Task MaxRooms_RejectsNewRoom(ServerKind kind)
    {
        await using var s = await TestServer.StartAsync(kind, "--Relay:MaxRooms=1");
        using var a = await s.ConnectRawAsync(NewRoom());
        var ex = await Assert.ThrowsAsync<WebSocketException>(() => s.ConnectRawAsync(NewRoom()));
        Assert.Contains("503", ex.Message + ex.InnerException?.Message);
    }

    [Theory]
    [ServerKinds]
    public async Task OversizeFrame_ClosesConnection(ServerKind kind)
    {
        await using var s = await TestServer.StartAsync(kind, "--Relay:MaxFrameBytes=1024");
        using var a = await s.ConnectRawAsync(NewRoom());
        await a.SendAsync(new byte[1024], WebSocketMessageType.Binary, true, CancellationToken.None); // at limit is fine
        await a.SendAsync(new byte[1025], WebSocketMessageType.Binary, true, CancellationToken.None);
        Assert.Equal(WebSocketCloseStatus.MessageTooBig, await ReadUntilClose(a));
    }

    [Theory]
    [ServerKinds]
    public async Task OversizeFrame_WellOverLimit_ClosesWith1009(ServerKind kind)
    {
        // max + 10 is refused by the server's codec itself (not by its own length check); it must still answer 1009.
        await using var s = await TestServer.StartAsync(kind, "--Relay:MaxFrameBytes=1024");
        using var a = await s.ConnectRawAsync(NewRoom());
        await a.SendAsync(new byte[1034], WebSocketMessageType.Binary, true, CancellationToken.None);
        Assert.Equal(WebSocketCloseStatus.MessageTooBig, await ReadUntilClose(a));
    }

    [Theory]
    [ServerKinds]
    public async Task LeftNotice_ReachesASurvivorThatStoppedReading(ServerKind kind)
    {
        await using var s = await TestServer.StartAsync(kind, "--Relay:SendTimeout=00:00:30", "--Relay:RatePerSecond=1000000", "--Relay:Burst=1000000");
        var room = NewRoom();
        using var b = await s.ConnectRawAsync(room); // the survivor: reads nothing until A is gone
        var a = await s.ConnectRawAsync(room);
        var frame = new byte[64 * 1024];
        var stalled = false;
        for (var i = 0; i < 20_000 && !stalled; i++)
        {
            // A send that cannot finish in 1 s means back-pressure reached the relay's path to B; cancelling it aborts A.
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            try { await a.SendAsync(frame, WebSocketMessageType.Binary, true, cts.Token); }
            catch (OperationCanceledException) { stalled = true; }
        }
        Assert.True(stalled, "sender never stalled");
        a.Abort();
        a.Dispose();

        var buf = new byte[128 * 1024];
        var binary = 0;
        using var rcts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        while (true)
        {
            var n = 0;
            ValueWebSocketReceiveResult r;
            do { r = await b.ReceiveAsync(buf.AsMemory(n), rcts.Token); n += r.Count; } while (!r.EndOfMessage);
            Assert.NotEqual(WebSocketMessageType.Close, r.MessageType);
            if (r.MessageType == WebSocketMessageType.Binary) { binary++; continue; }
            if (Encoding.UTF8.GetString(buf, 0, n) == "left") break;
        }
        Assert.True(binary > 0);
    }

    [Theory]
    [ServerKinds]
    public async Task RateLimit_ClosesConnection(ServerKind kind)
    {
        await using var s = await TestServer.StartAsync(kind, "--Relay:RatePerSecond=1", "--Relay:Burst=5");
        using var a = await s.ConnectRawAsync(NewRoom());
        for (var i = 0; i < 50; i++)
        {
            try { await a.SendAsync(new byte[] { 1 }, WebSocketMessageType.Binary, true, CancellationToken.None); }
            catch (WebSocketException) { break; } // server already closed
        }
        Assert.Equal(WebSocketCloseStatus.PolicyViolation, await ReadUntilClose(a));
    }

    [Theory]
    [ServerKinds]
    public async Task IdleConnection_IsClosed(ServerKind kind)
    {
        await using var s = await TestServer.StartAsync(kind, "--Relay:IdleTimeout=00:00:01");
        using var a = await s.ConnectRawAsync(NewRoom());
        Assert.Equal(WebSocketCloseStatus.PolicyViolation, await ReadUntilClose(a));
    }

    [Theory]
    [ServerKinds]
    public async Task Rooms_AreIsolated(ServerKind kind)
    {
        await using var s = await TestServer.StartAsync(kind);
        var r1 = NewRoom(); var r2 = NewRoom();
        await using var a1 = NewClient(s, r1); await using var b1 = NewClient(s, r1);
        await using var a2 = NewClient(s, r2); await using var b2 = NewClient(s, r2);
        foreach (var c in new[] { a1, b1, a2, b2 }) c.Start();
        foreach (var c in new[] { a1, b1, a2, b2 }) await WaitState(c, RelayState.PeerPresent);

        var e1 = b1.ReceiveAsync().GetAsyncEnumerator(); // not disposed: a MoveNext stays pending below
        var e2 = b2.ReceiveAsync().GetAsyncEnumerator();
        await a1.SendAsync(new byte[] { 1 });
        await a2.SendAsync(new byte[] { 2 });
        Assert.Equal(new byte[] { 1 }, await Next(e1));
        Assert.Equal(new byte[] { 2 }, await Next(e2));
        // nothing further leaked into either room
        var extra = e1.MoveNextAsync().AsTask();
        Assert.NotSame(extra, await Task.WhenAny(extra, Task.Delay(300)));
    }

    [Theory]
    [ServerKinds]
    public async Task ServerKill_ClientsReconnectAfterRestart(ServerKind kind)
    {
        await using var s = await TestServer.StartAsync(kind);
        var room = NewRoom();
        await using var a = NewClient(s, room); await using var b = NewClient(s, room);
        a.Start(); b.Start();
        await WaitState(a, RelayState.PeerPresent); await WaitState(b, RelayState.PeerPresent);

        await s.KillAsync();
        await WaitState(a, RelayState.Disconnected); await WaitState(b, RelayState.Disconnected);
        await s.RestartAsync();
        await WaitState(a, RelayState.PeerPresent); await WaitState(b, RelayState.PeerPresent);

        await using var eb = b.ReceiveAsync().GetAsyncEnumerator();
        await a.SendAsync(new byte[] { 42 });
        Assert.Equal(new byte[] { 42 }, await Next(eb));
    }

    [Theory]
    [ServerKinds]
    public async Task PerIpCap_RejectsExcessConnectionsWith429(ServerKind kind)
    {
        await using var s = await TestServer.StartAsync(kind, "--Relay:MaxConnectionsPerIp=2");
        using var a = await s.ConnectRawAsync(NewRoom());
        using var b = await s.ConnectRawAsync(NewRoom());
        var ex = await Assert.ThrowsAsync<WebSocketException>(() => s.ConnectRawAsync(NewRoom()));
        Assert.Contains("429", ex.Message);
    }

    [Theory]
    [ServerKinds]
    public async Task ForwardedFor_IsIgnoredByDefault(ServerKind kind)
    {
        await using var s = await TestServer.StartAsync(kind, "--Relay:MaxConnectionsPerIp=1");
        using var a = await s.ConnectRawAsync(NewRoom(), "203.0.113.1");
        var ex = await Assert.ThrowsAsync<WebSocketException>(() => s.ConnectRawAsync(NewRoom(), "203.0.113.2"));
        Assert.Contains("429", ex.Message);
    }

    [Theory]
    [ServerKinds]
    public async Task ForwardedFor_FromATrustedProxy_KeysThePerIpCapOnTheFirstAddress(ServerKind kind)
    {
        await using var s = await TestServer.StartAsync(kind, "--Relay:MaxConnectionsPerIp=1", "--Relay:TrustForwardedFor=true", "--Relay:TrustedProxies=10.9.9.9, 127.0.0.1");
        using var a = await s.ConnectRawAsync(NewRoom(), "203.0.113.1, 10.0.0.1");
        using var b = await s.ConnectRawAsync(NewRoom(), "203.0.113.2");
        var ex = await Assert.ThrowsAsync<WebSocketException>(() => s.ConnectRawAsync(NewRoom(), "203.0.113.1"));
        Assert.Contains("429", ex.Message);
    }

    [Theory]
    [ServerKinds]
    public async Task ForwardedFor_FromAnUntrustedPeer_IsIgnored(ServerKind kind)
    {
        await using var s = await TestServer.StartAsync(kind, "--Relay:MaxConnectionsPerIp=1", "--Relay:TrustForwardedFor=true", "--Relay:TrustedProxies=10.9.9.9");
        using var a = await s.ConnectRawAsync(NewRoom(), "203.0.113.1");
        var ex = await Assert.ThrowsAsync<WebSocketException>(() => s.ConnectRawAsync(NewRoom(), "203.0.113.2"));
        Assert.Contains("429", ex.Message);
    }

    [Theory]
    [ServerKinds]
    public async Task RoomId_NeverAppearsInServerLogs_EvenAsPrefix(ServerKind kind)
    {
        await using var s = await TestServer.StartAsync(kind);
        var room = NewRoom();
        using (var a = await s.ConnectRawAsync(room)) { await Task.Delay(200); }
        await Task.Delay(300);
        Assert.NotEmpty(s.Logs.Lines);
        Assert.DoesNotContain(s.Logs.Lines, l => l.Contains(room[..6], StringComparison.Ordinal));
    }

    [Theory]
    [ServerKinds]
    public async Task Payload_NeverAppearsInServerLogs(ServerKind kind)
    {
        await using var s = await TestServer.StartAsync(kind);
        var room = NewRoom();
        await using var a = NewClient(s, room); await using var b = NewClient(s, room);
        a.Start(); b.Start();
        await WaitState(a, RelayState.PeerPresent); await WaitState(b, RelayState.PeerPresent);
        var marker = "SECRET-PAYLOAD-MARKER-0123456789";
        var bytes = Encoding.UTF8.GetBytes(marker);
        await using var eb = b.ReceiveAsync().GetAsyncEnumerator();
        await a.SendAsync(bytes);
        Assert.Equal(bytes, await Next(eb));
        await a.DisposeAsync(); await b.DisposeAsync();
        await Task.Delay(200);

        var all = string.Join("\n", s.Logs.Lines);
        Assert.NotEmpty(s.Logs.Lines);
        Assert.DoesNotContain(marker, all);
        Assert.DoesNotContain(Convert.ToBase64String(bytes), all);
        Assert.DoesNotContain(Convert.ToHexString(bytes), all, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(room, all); // full room id (a shared-key derivative) is not logged either
    }

    [Fact]
    public async Task Client_RefusesInsecureUrlUnlessAllowed()
    {
        var room = NewRoom();
        Assert.Throws<ArgumentException>(() => new RelayClient(new Uri("ws://example.com/relay"), room));
        Assert.Throws<ArgumentException>(() => new RelayClient(new Uri("http://example.com/relay"), room, allowInsecure: true));
        Assert.Throws<ArgumentException>(() => new RelayClient(new Uri("wss://example.com/relay"), "bad-room"));
        await using var ok = new RelayClient(new Uri("wss://example.com/relay"), room);
        await using var ok2 = new RelayClient(new Uri("ws://127.0.0.1/relay"), room, allowInsecure: true);
    }

    [Theory]
    [ServerKinds]
    public async Task Client_RejectsOversizeSend_AndSendWhileDisconnected(ServerKind kind)
    {
        await using var s = await TestServer.StartAsync(kind);
        await using var a = NewClient(s, NewRoom());
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await a.SendAsync(new byte[1]));
        a.Start();
        await WaitState(a, RelayState.Connected);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await a.SendAsync(new byte[65537]));
    }

    [Theory]
    [ServerKinds]
    public async Task Client_CancellationEndsReceiveAndDisposeIsClean(ServerKind kind)
    {
        await using var s = await TestServer.StartAsync(kind);
        var a = NewClient(s, NewRoom());
        a.Start();
        await WaitState(a, RelayState.Connected);
        using var cts = new CancellationTokenSource(200);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => { await foreach (var _ in a.ReceiveAsync(cts.Token)) { } });
        await a.DisposeAsync();
        Assert.Equal(RelayState.Disconnected, a.State);
    }
}
