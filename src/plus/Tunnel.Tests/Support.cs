using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Logging;
using MwbPlus.Relay;

namespace MwbPlus.Tunnel.Tests;

/// <summary>In-process relay plus helpers to start tunnel hosts on it.</summary>
sealed class Rig : IAsyncDisposable
{
    public const string Key = "AbCdEfGh12345678";
    readonly WebApplication _relay;
    readonly List<IAsyncDisposable> _owned = [];
    readonly CancellationTokenSource _cts = new();
    readonly List<Task> _runs = [];
    public Uri Url { get; }
    /// <summary>Tunnel log lines ("127.0.0.2: ...") and relay server lines ("relay-server: ...").</summary>
    public ConcurrentQueue<string> Log { get; }

    Rig(WebApplication relay, Uri url, ConcurrentQueue<string> log) => (_relay, Url, Log) = (relay, url, log);

    public static async Task<Rig> StartAsync()
    {
        var q = new ConcurrentQueue<string>();
        var app = RelayApp.Build(["--urls", "http://127.0.0.1:0"], b => { b.Logging.ClearProviders(); b.Logging.AddProvider(new QLog(q)); });
        await app.StartAsync();
        return new Rig(app, new Uri($"ws://127.0.0.1:{new Uri(app.Urls.First()).Port}/relay"), q);
    }

    public RelayClient Client(string room)
    {
        var rc = new RelayClient(Url, room, allowInsecure: true, new RelayClientOptions { InitialBackoff = TimeSpan.FromMilliseconds(100) });
        rc.Start();
        return rc;
    }

    public static TunnelOptions Options(string listen, int[] ports, string key = Key, int maxStreams = 64) =>
        new(key, IPAddress.Parse(listen), IPAddress.Loopback, ports, maxStreams)
        {
            HandshakeRetry = TimeSpan.FromMilliseconds(100),
            HandshakeTimeout = TimeSpan.FromSeconds(10),
        };

    /// <summary>Starts a host on its own relay client (room from the key unless given).</summary>
    public (TunnelHost Host, RelayClient Relay) Host(TunnelOptions o, string? room = null, TimeProvider? time = null)
    {
        var rc = Client(room ?? TunnelHost.RoomFor(o.Key));
        var name = o.ListenAddress.ToString();
        var h = new TunnelHost(o, rc, m => Log.Enqueue($"{name}: {m}"), time);
        _runs.Add(h.RunAsync(_cts.Token));
        _owned.Add(rc);
        return (h, rc);
    }

    public static Task BothReadyAsync(TunnelHost a, TunnelHost b) =>
        Wait.UntilAsync(() => a.Session is { Verified: true } && b.Session is { Verified: true }, 15000, "both sessions verified");

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        foreach (var r in _runs) await r;
        foreach (var o in _owned) await o.DisposeAsync();
        await _relay.DisposeAsync();
    }
}

/// <summary>Relay server log into the rig's log, so a failing test shows e.g. a rate-limit close.</summary>
sealed class QLog(ConcurrentQueue<string> q) : ILoggerProvider, ILogger
{
    public ILogger CreateLogger(string c) => this;
    public void Dispose() { }
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel l) => true;
    public void Log<TState>(LogLevel l, EventId id, TState s, Exception? e, Func<TState, Exception?, string> f) { if (l >= LogLevel.Information) q.Enqueue($"relay-server: {f(s, e)} {e?.Message}"); }
}

/// <summary>TCP echo: echoes until EOF, then half-closes. On 127.0.0.1, or bound exactly like MWB's own listener
/// (TcpListener.Create: dual-mode [::] on every interface) when <paramref name="mwbStyle"/> is set.</summary>
sealed class EchoServer : IDisposable
{
    readonly TcpListener _l;
    public int Port { get; }
    public int Accepted;
    public long BytesReceived;

    public EchoServer(bool mwbStyle = false, int port = 0)
    {
        _l = mwbStyle ? TcpListener.Create(port) : new TcpListener(IPAddress.Loopback, port);
        _l.Start();
        Port = ((IPEndPoint)_l.LocalEndpoint).Port;
        _ = Task.Run(AcceptLoop);
    }

    async Task AcceptLoop()
    {
        while (true)
        {
            Socket s;
            try { s = await _l.AcceptSocketAsync(); }
            catch (Exception e) when (e is SocketException or ObjectDisposedException) { return; }
            Interlocked.Increment(ref Accepted);
            _ = Task.Run(async () =>
            {
                using var _ = s;
                var buf = new byte[8192];
                try
                {
                    int n;
                    while ((n = await s.ReceiveAsync(buf)) > 0)
                    {
                        Interlocked.Add(ref BytesReceived, n);
                        await new NetworkStream(s, false).WriteAsync(buf.AsMemory(0, n));
                    }
                    s.Shutdown(SocketShutdown.Send);
                }
                catch (SocketException) { } // client aborted: nothing to echo to
            });
        }
    }

    public void Dispose() => _l.Stop();
}

static class Net
{
    public static async Task<Socket> ConnectAsync(string address, int port)
    {
        var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        await s.ConnectAsync(IPAddress.Parse(address), port);
        return s;
    }

    /// <summary>Sends data, half-closes, and reads everything back until the far side closes.</summary>
    public static async Task<byte[]> EchoAsync(Socket s, byte[] data)
    {
        var send = Task.Run(async () =>
        {
            var ns = new NetworkStream(s, false);
            for (int o = 0; o < data.Length; o += 7000) await ns.WriteAsync(data.AsMemory(o, Math.Min(7000, data.Length - o)));
            s.Shutdown(SocketShutdown.Send);
        });
        var got = await ReadToEndAsync(s);
        await send;
        return got;
    }

    public static async Task<byte[]> ReadToEndAsync(Socket s)
    {
        var ms = new MemoryStream();
        var buf = new byte[16384];
        int n;
        while ((n = await s.ReceiveAsync(buf)) > 0) ms.Write(buf, 0, n);
        return ms.ToArray();
    }

    /// <summary>True once the connection is closed by the far side (EOF or reset).</summary>
    public static async Task<bool> ClosedWithinAsync(Socket s, int ms)
    {
        using var cts = new CancellationTokenSource(ms);
        var buf = new byte[1024];
        try
        {
            while (await s.ReceiveAsync(buf, SocketFlags.None, cts.Token) > 0) { }
            return true;
        }
        catch (SocketException) { return true; }
        catch (OperationCanceledException) { return false; }
    }

    public static byte[] Random(int n, int seed) { var b = new byte[n]; new Random(seed).NextBytes(b); return b; }
    public static byte[] Ascii(string s) => Encoding.ASCII.GetBytes(s);
}

static class Wait
{
    public static async Task UntilAsync(Func<bool> cond, int timeoutMs = 8000, string? what = null)
    {
        var end = Environment.TickCount64 + timeoutMs;
        while (!cond())
        {
            if (Environment.TickCount64 > end) throw new TimeoutException($"timed out waiting for {what ?? "condition"}");
            await Task.Delay(20);
        }
    }
}
