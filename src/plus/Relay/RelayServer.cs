using System.Net;
using System.Net.WebSockets;
using System.Text;

namespace MwbPlus.Relay;

public static class RelayApp
{
    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        var options = builder.Configuration.GetSection("Relay").Get<RelayOptions>() ?? new RelayOptions();
        options.Validate();
        configure?.Invoke(builder);
        // The default request log line prints the full URL including ?room=, a secret-derived id. Keep it out of the logs.
        builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton<RoomRegistry>();

        var app = builder.Build();
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });
        app.MapGet("/healthz", () => Results.Ok());
        app.Map("/relay", RelayEndpoint.HandleAsync);
        return app;
    }
}

/// <summary>One side of a room. Sends are serialized; payloads are only ever passed through, never logged.</summary>
public sealed class Peer
{
    readonly SemaphoreSlim _sendLock = new(1, 1);
    public WebSocket? Socket { get; set; }
    public bool Ready { get; set; } // guarded by the room lock

    public async Task<bool> TrySendAsync(WebSocketMessageType type, ReadOnlyMemory<byte> data, TimeSpan timeout, ILogger log)
    {
        var ws = Socket;
        if (ws is null || ws.State != WebSocketState.Open) return false;
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            await _sendLock.WaitAsync(cts.Token);
            try { await ws.SendAsync(data, type, true, cts.Token); }
            finally { _sendLock.Release(); }
            return true;
        }
        catch (Exception e) when (e is OperationCanceledException or WebSocketException or ObjectDisposedException or InvalidOperationException)
        {
            log.LogWarning("Send to peer failed ({Reason}); dropping that peer.", e.GetType().Name);
            ws.Abort(); // unblocks the peer's own reader loop so it is cleaned up
            return false;
        }
    }
}

public sealed class RoomRegistry(RelayOptions options)
{
    readonly object _gate = new();
    readonly Dictionary<string, Peer?[]> _rooms = new(StringComparer.Ordinal);
    readonly Dictionary<string, int> _perIp = new(StringComparer.Ordinal);

    public bool TryAcquireIp(string ip)
    {
        lock (_gate)
        {
            _perIp.TryGetValue(ip, out var n);
            if (n >= options.MaxConnectionsPerIp) return false;
            _perIp[ip] = n + 1;
            return true;
        }
    }

    public void ReleaseIp(string ip)
    {
        lock (_gate)
        {
            if (!_perIp.TryGetValue(ip, out var n)) return;
            if (n <= 1) _perIp.Remove(ip); else _perIp[ip] = n - 1;
        }
    }

    /// <summary>Returns 0 when joined, else the HTTP status to reject with (409 room full, 503 server full).</summary>
    public int TryJoin(string room, Peer peer)
    {
        lock (_gate)
        {
            if (!_rooms.TryGetValue(room, out var slots))
            {
                if (_rooms.Count >= options.MaxRooms) return StatusCodes.Status503ServiceUnavailable;
                _rooms[room] = slots = new Peer?[2];
            }
            var i = Array.IndexOf(slots, null);
            if (i < 0) return StatusCodes.Status409Conflict;
            slots[i] = peer;
            return 0;
        }
    }

    public Peer? Other(string room, Peer me)
    {
        lock (_gate) return _rooms.TryGetValue(room, out var s) ? s.FirstOrDefault(p => p is not null && p != me) : null;
    }

    /// <summary>Marks the peer ready; returns the other peer if it is ready too (both should then be told).</summary>
    public Peer? MarkReady(string room, Peer me)
    {
        lock (_gate)
        {
            me.Ready = true;
            var o = _rooms[room].FirstOrDefault(p => p is not null && p != me);
            return o is { Ready: true } ? o : null;
        }
    }

    /// <summary>Removes the peer; returns the remaining ready peer, if any.</summary>
    public Peer? Leave(string room, Peer me)
    {
        lock (_gate)
        {
            var slots = _rooms[room];
            var i = Array.IndexOf(slots, me);
            if (i >= 0) slots[i] = null;
            var o = slots.FirstOrDefault(p => p is not null);
            if (o is null) _rooms.Remove(room);
            return o is { Ready: true } && me.Ready ? o : null;
        }
    }

    public int RoomCount { get { lock (_gate) return _rooms.Count; } }
}

public static class RelayEndpoint
{
    static readonly byte[] Joined = "joined"u8.ToArray();
    static readonly byte[] Left = "left"u8.ToArray();
    static readonly byte[] Ping = "ping"u8.ToArray();

    public static async Task HandleAsync(HttpContext ctx, RoomRegistry rooms, RelayOptions opt, ILoggerFactory lf)
    {
        var log = lf.CreateLogger("MwbPlus.Relay");
        if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = StatusCodes.Status400BadRequest; return; }
        var room = ctx.Request.Query["room"].ToString();
        if (!RoomId.IsValid(room)) { ctx.Response.StatusCode = StatusCodes.Status400BadRequest; return; }

        var ip = ClientIp(ctx, opt);
        if (!rooms.TryAcquireIp(ip)) { log.LogInformation("Rejected join: per-IP connection cap"); ctx.Response.StatusCode = StatusCodes.Status429TooManyRequests; return; }
        var peer = new Peer();
        var rejected = rooms.TryJoin(room, peer);
        if (rejected != 0)
        {
            rooms.ReleaseIp(ip);
            log.LogInformation("Rejected join: {Status}", rejected);
            ctx.Response.StatusCode = rejected;
            return;
        }

        try
        {
            var ws = peer.Socket = await ctx.WebSockets.AcceptWebSocketAsync();
            log.LogInformation("Peer joined a room");
            var other = rooms.MarkReady(room, peer);
            if (other is not null)
            {
                await peer.TrySendAsync(WebSocketMessageType.Text, Joined, opt.SendTimeout, log);
                await other.TrySendAsync(WebSocketMessageType.Text, Joined, opt.SendTimeout, log);
            }
            await PumpAsync(ctx, ws, room, peer, rooms, opt, log);
        }
        finally
        {
            var remaining = rooms.Leave(room, peer);
            rooms.ReleaseIp(ip);
            log.LogInformation("Peer left a room");
            if (remaining is not null) await remaining.TrySendAsync(WebSocketMessageType.Text, Left, opt.SendTimeout, log);
            peer.Socket?.Dispose();
        }
    }

    /// <summary>The per-IP cap key: the TCP peer, or with TrustForwardedFor the first X-Forwarded-For address when the peer is a trusted proxy.</summary>
    static string ClientIp(HttpContext ctx, RelayOptions opt)
    {
        var peer = ctx.Connection.RemoteIpAddress;
        if (peer is null) return "unknown";
        peer = RelayOptions.Canonical(peer);
        if (opt.TrustForwardedFor && opt.ProxyAddresses().Contains(peer)
            && IPAddress.TryParse(ctx.Request.Headers["X-Forwarded-For"].ToString().Split(',')[0].Trim(), out var fwd))
            return RelayOptions.Canonical(fwd).ToString();
        return peer.ToString(); // unparseable or missing header: count the proxy itself
    }

    static async Task PumpAsync(HttpContext ctx, WebSocket ws, string room, Peer peer, RoomRegistry rooms, RelayOptions opt, ILogger log)
    {
        var bucket = new TokenBucket(opt.RatePerSecond, opt.Burst);
        var buf = new byte[opt.MaxFrameBytes];
        // Cancelling a pending ReceiveAsync aborts the socket, so idleness is handled by sending Close instead;
        // the client's Close reply then completes the pending receive.
        using var idle = new CancellationTokenSource();
        using var reg = idle.Token.Register(() => _ = IdleCloseAsync(ws, log));
        while (ws.State == WebSocketState.Open)
        {
            int n = 0;
            ValueWebSocketReceiveResult r;
            idle.CancelAfter(opt.IdleTimeout);
            try
            {
                do
                {
                    if (n == buf.Length) { await CloseAsync(ws, WebSocketCloseStatus.MessageTooBig, "frame too large", log); return; }
                    r = await ws.ReceiveAsync(buf.AsMemory(n), ctx.RequestAborted);
                    n += r.Count;
                } while (!r.EndOfMessage && r.MessageType != WebSocketMessageType.Close);
            }
            catch (Exception e) when (e is OperationCanceledException or WebSocketException)
            {
                log.LogDebug("Connection ended abruptly ({Reason})", e.GetType().Name);
                return;
            }

            if (r.MessageType == WebSocketMessageType.Close) { await CloseAsync(ws, WebSocketCloseStatus.NormalClosure, "bye", log); return; }
            if (!bucket.TryTake()) { await CloseAsync(ws, WebSocketCloseStatus.PolicyViolation, "rate limit", log); return; }

            if (r.MessageType == WebSocketMessageType.Text)
            {
                // The only text a client may send is the keep-alive "ping"; it is consumed here, never forwarded.
                if (!buf.AsSpan(0, n).SequenceEqual(Ping)) { await CloseAsync(ws, WebSocketCloseStatus.InvalidMessageType, "binary only", log); return; }
                continue;
            }
            var other = rooms.Other(room, peer);
            if (other is not null) await other.TrySendAsync(WebSocketMessageType.Binary, buf.AsMemory(0, n), opt.SendTimeout, log);
        }
    }

    static async Task IdleCloseAsync(WebSocket ws, ILogger log)
    {
        log.LogInformation("Closing connection: idle timeout");
        if (ws.State != WebSocketState.Open) return;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await ws.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, "idle timeout", cts.Token); }
        catch (Exception e) when (e is OperationCanceledException or WebSocketException or ObjectDisposedException)
        {
            log.LogDebug("Idle close incomplete ({Reason}); aborting.", e.GetType().Name);
            ws.Abort();
        }
    }

    static async Task CloseAsync(WebSocket ws, WebSocketCloseStatus status, string reason, ILogger log)
    {
        log.LogInformation("Closing connection: {Status} ({Reason})", status, reason);
        if (ws.State is not (WebSocketState.Open or WebSocketState.CloseReceived)) return;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await ws.CloseAsync(status, reason, cts.Token); }
        catch (Exception e) when (e is OperationCanceledException or WebSocketException)
        {
            log.LogDebug("Close handshake incomplete ({Reason}); aborting.", e.GetType().Name);
            ws.Abort();
        }
    }
}
