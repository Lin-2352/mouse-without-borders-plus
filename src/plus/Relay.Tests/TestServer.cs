using System.Collections.Concurrent;
using System.Net.WebSockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Logging;
using MwbPlus.Relay;

namespace MwbPlus.Relay.Tests;

public sealed class CapturingLoggerProvider : ILoggerProvider
{
    public ConcurrentQueue<string> Lines { get; } = new();
    public ILogger CreateLogger(string categoryName) => new L(this, categoryName);
    public void Dispose() { }
    sealed class L(CapturingLoggerProvider p, string cat) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => p.Lines.Enqueue($"{cat} {logLevel} {formatter(state, exception)} {exception}");
    }
}

public enum ServerKind { InProc, Rust }

/// <summary>Runs every test that takes a ServerKind once against the C# relay (in-process) and once against the Rust binary.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class ServerKindsAttribute : Xunit.Sdk.DataAttribute
{
    public override IEnumerable<object[]> GetData(System.Reflection.MethodInfo testMethod)
    {
        yield return new object[] { ServerKind.InProc };
        yield return new object[] { ServerKind.Rust };
    }
}

public sealed class TestServer : IAsyncDisposable
{
    public ServerKind Kind { get; }
    public WebApplication App { get; private set; } = null!;
    System.Diagnostics.Process? _proc;
    public CapturingLoggerProvider Logs { get; } = new();
    public int Port { get; private set; }
    public Uri Url => new($"ws://127.0.0.1:{Port}/relay");
    readonly string[] _args;

    TestServer(ServerKind kind, string[] args) { Kind = kind; _args = args; }

    public static async Task<TestServer> StartAsync(ServerKind kind, params string[] config)
    {
        var s = new TestServer(kind, config);
        await s.StartInternalAsync(0);
        return s;
    }

    /// <summary>MWBPLUS_RELAY_BIN, else src/rust/target/release/mwbplus-relay[.exe] found by walking up from the test binary. Missing is a hard failure, never a skip.</summary>
    static string RustBinary()
    {
        var env = Environment.GetEnvironmentVariable("MWBPLUS_RELAY_BIN");
        var tried = new List<string>();
        if (!string.IsNullOrEmpty(env)) { if (File.Exists(env)) return env; tried.Add(env); }
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            foreach (var name in new[] { "mwbplus-relay.exe", "mwbplus-relay" })
            {
                var p = Path.Combine(d.FullName, "src", "rust", "target", "release", name);
                if (File.Exists(p)) return p;
            }
        tried.Add($"src/rust/target/release/mwbplus-relay[.exe] in any parent of {AppContext.BaseDirectory}");
        throw new InvalidOperationException("Rust relay binary not found (tried: " + string.Join("; ", tried) +
            "). Build it with 'cargo build --release' in src/rust or set MWBPLUS_RELAY_BIN. Rust-kind tests are never skipped.");
    }

    static int FreePort()
    {
        var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        l.Start();
        try { return ((System.Net.IPEndPoint)l.LocalEndpoint).Port; } finally { l.Stop(); }
    }

    async Task StartRustAsync(int port)
    {
        if (port == 0) port = FreePort();
        var psi = new System.Diagnostics.ProcessStartInfo(RustBinary()) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        psi.ArgumentList.Add("--urls");
        psi.ArgumentList.Add($"http://127.0.0.1:{port}");
        foreach (var a in _args) psi.ArgumentList.Add(a);
        var p = _proc = new System.Diagnostics.Process { StartInfo = psi };
        p.OutputDataReceived += (_, e) => { if (e.Data is not null) Logs.Lines.Enqueue("rust " + e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data is not null) Logs.Lines.Enqueue("rust " + e.Data); };
        p.Start();
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        Port = port;
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (true)
        {
            if (p.HasExited) throw new InvalidOperationException($"Rust relay exited with {p.ExitCode}: {string.Join(" | ", Logs.Lines)}");
            try { using var c = new System.Net.Sockets.TcpClient(); await c.ConnectAsync(System.Net.IPAddress.Loopback, port); return; }
            catch (System.Net.Sockets.SocketException) when (DateTime.UtcNow < deadline) { await Task.Delay(50); }
        }
    }

    async Task StartInternalAsync(int port)
    {
        if (Kind == ServerKind.Rust) { await StartRustAsync(port); return; }
        App = RelayApp.Build(new[] { "--urls", $"http://127.0.0.1:{port}" }.Concat(_args).ToArray(), b =>
        {
            b.Logging.ClearProviders();
            b.Logging.SetMinimumLevel(LogLevel.Trace);
            b.Logging.AddProvider(Logs);
        });
        await App.StartAsync();
        Port = new Uri(App.Urls.First()).Port;
    }

    public async Task KillAsync()
    {
        if (Kind == ServerKind.Rust)
        {
            if (_proc is null) return;
            try { _proc.Kill(true); await _proc.WaitForExitAsync(); } catch (InvalidOperationException) { /* already gone */ }
            _proc.Dispose();
            _proc = null;
            return;
        }
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        try { await App.StopAsync(cts.Token); } catch (OperationCanceledException) { /* forced stop is the point */ }
        await App.DisposeAsync();
    }

    public async Task RestartAsync()
    {
        await KillAsync();
        await StartInternalAsync(Port);
    }

    public async Task<ClientWebSocket> ConnectRawAsync(string room)
    {
        var ws = new ClientWebSocket();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await ws.ConnectAsync(new Uri($"{Url}?room={room}"), cts.Token);
        return ws;
    }

    /// <summary>As <see cref="ConnectRawAsync(string)"/>, sending an X-Forwarded-For header.</summary>
    public async Task<ClientWebSocket> ConnectRawAsync(string room, string forwardedFor)
    {
        var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("X-Forwarded-For", forwardedFor);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await ws.ConnectAsync(new Uri($"{Url}?room={room}"), cts.Token);
        return ws;
    }

    public async ValueTask DisposeAsync()
    {
        if (Kind == ServerKind.Rust) await KillAsync();
        else await App.DisposeAsync();
    }
}
