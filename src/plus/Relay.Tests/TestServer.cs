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

public sealed class TestServer : IAsyncDisposable
{
    public WebApplication App { get; private set; } = null!;
    public CapturingLoggerProvider Logs { get; } = new();
    public int Port { get; private set; }
    public Uri Url => new($"ws://127.0.0.1:{Port}/relay");
    readonly string[] _args;

    TestServer(string[] args) => _args = args;

    public static async Task<TestServer> StartAsync(int port = 0, params string[] config)
    {
        var s = new TestServer(config);
        await s.StartInternalAsync(port);
        return s;
    }

    async Task StartInternalAsync(int port)
    {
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

    public ValueTask DisposeAsync() => App.DisposeAsync();
}
