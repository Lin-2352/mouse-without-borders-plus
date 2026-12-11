using System.Net.WebSockets;
using System.Threading.Channels;
using Microsoft.Extensions.Logging.Abstractions;

namespace MwbPlus.Relay;

public sealed class RelayClientOptions
{
    public int MaxFrameBytes { get; set; } = 64 * 1024;
    public TimeSpan InitialBackoff { get; set; } = TimeSpan.FromMilliseconds(500);
    public TimeSpan MaxBackoff { get; set; } = TimeSpan.FromSeconds(30);
    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(15);
    /// <summary>Must be well below the server's IdleTimeout (default 2 min).</summary>
    public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(30);
}

/// <summary>Relay client over ClientWebSocket. Call <see cref="Start"/>; it reconnects with jittered exponential backoff until disposed.</summary>
public sealed class RelayClient : IFrameTransport
{
    static readonly byte[] Ping = "ping"u8.ToArray();
    readonly Uri _uri;
    readonly RelayClientOptions _opt;
    readonly ILogger _log;
    readonly Channel<ReadOnlyMemory<byte>> _inbox = Channel.CreateBounded<ReadOnlyMemory<byte>>(new BoundedChannelOptions(1024) { FullMode = BoundedChannelFullMode.Wait });
    readonly SemaphoreSlim _sendLock = new(1, 1);
    readonly CancellationTokenSource _cts = new();
    readonly object _stateGate = new();
    ClientWebSocket? _ws;
    Task? _loop;
    RelayState _state;
    int _disposed;

    public RelayClient(Uri relayUrl, string roomId, bool allowInsecure = false, RelayClientOptions? options = null, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(relayUrl);
        if (!RoomId.IsValid(roomId)) throw new ArgumentException("Room id must be a 43-char base64url string.", nameof(roomId));
        var scheme = relayUrl.Scheme;
        if (!(scheme == "wss" || (allowInsecure && scheme == "ws")))
            throw new ArgumentException("Relay URL must be wss:// (ws:// only with allowInsecure=true).", nameof(relayUrl));
        _opt = options ?? new RelayClientOptions();
        _log = logger ?? NullLogger.Instance;
        _uri = new UriBuilder(relayUrl) { Query = "room=" + roomId }.Uri;
    }

    public RelayState State { get { lock (_stateGate) return _state; } }
    public event Action<RelayState>? StateChanged;

    public void Start()
    {
        if (_loop is not null) throw new InvalidOperationException("Already started.");
        _loop = Task.Run(() => RunAsync(_cts.Token));
    }

    public IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken cancellationToken = default)
        => _inbox.Reader.ReadAllAsync(cancellationToken);

    public async Task SendAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken = default)
    {
        if (frame.Length > _opt.MaxFrameBytes) throw new ArgumentOutOfRangeException(nameof(frame), $"Frame exceeds {_opt.MaxFrameBytes} bytes.");
        var ws = _ws;
        if (ws is null || ws.State != WebSocketState.Open) throw new InvalidOperationException("Not connected to the relay.");
        await _sendLock.WaitAsync(cancellationToken);
        try { await ws.SendAsync(frame, WebSocketMessageType.Binary, true, cancellationToken); }
        finally { _sendLock.Release(); }
    }

    async Task RunAsync(CancellationToken ct)
    {
        var attempt = 0;
        while (!ct.IsCancellationRequested)
        {
            SetState(RelayState.Connecting);
            using var ws = new ClientWebSocket();
            ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
            try
            {
                using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    connectCts.CancelAfter(_opt.ConnectTimeout);
                    await ws.ConnectAsync(_uri, connectCts.Token);
                }
                attempt = 0;
                _ws = ws;
                SetState(RelayState.Connected);
                await PumpAsync(ws, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception e) when (e is WebSocketException or OperationCanceledException or IOException or HttpRequestException)
            {
                _log.LogWarning("Relay connection failed: {Message}", e.Message);
            }
            finally { _ws = null; }

            SetState(RelayState.Disconnected);
            try { await Task.Delay(Backoff(attempt++), ct); }
            catch (OperationCanceledException) { break; }
        }
        SetState(RelayState.Disconnected);
        _inbox.Writer.TryComplete();
    }

    TimeSpan Backoff(int attempt)
    {
        var ceiling = Math.Min(_opt.MaxBackoff.TotalMilliseconds, _opt.InitialBackoff.TotalMilliseconds * Math.Pow(2, Math.Min(attempt, 20)));
        return TimeSpan.FromMilliseconds(ceiling / 2 + Random.Shared.NextDouble() * ceiling / 2); // equal jitter
    }

    async Task PumpAsync(ClientWebSocket ws, CancellationToken ct)
    {
        using var pumpCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var heartbeat = HeartbeatAsync(ws, pumpCts.Token);
        try { await ReceiveLoopAsync(ws, pumpCts.Token); }
        finally
        {
            pumpCts.Cancel();
            try { await heartbeat; }
            catch (OperationCanceledException) { /* expected on shutdown */ }
            if (ct.IsCancellationRequested) await CloseQuietlyAsync(ws, WebSocketCloseStatus.NormalClosure);
        }
    }

    async Task HeartbeatAsync(ClientWebSocket ws, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_opt.HeartbeatInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                await _sendLock.WaitAsync(ct);
                try { await ws.SendAsync(Ping, WebSocketMessageType.Text, true, ct); }
                finally { _sendLock.Release(); }
            }
        }
        catch (WebSocketException e)
        {
            _log.LogWarning("Heartbeat failed: {Message}", e.Message);
            ws.Abort(); // ends the receive loop so the outer loop reconnects
        }
    }

    async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buf = new byte[_opt.MaxFrameBytes];
        while (ws.State == WebSocketState.Open)
        {
            var n = 0;
            ValueWebSocketReceiveResult r;
            do
            {
                if (n == buf.Length) { await CloseQuietlyAsync(ws, WebSocketCloseStatus.MessageTooBig); return; }
                r = await ws.ReceiveAsync(buf.AsMemory(n), ct);
                n += r.Count;
            } while (!r.EndOfMessage && r.MessageType != WebSocketMessageType.Close);

            switch (r.MessageType)
            {
                case WebSocketMessageType.Close:
                    await CloseQuietlyAsync(ws, WebSocketCloseStatus.NormalClosure);
                    return;
                case WebSocketMessageType.Text:
                    var text = System.Text.Encoding.UTF8.GetString(buf, 0, n);
                    if (text == "joined") SetState(RelayState.PeerPresent);
                    else if (text == "left") SetState(RelayState.Connected);
                    else _log.LogDebug("Ignoring unknown control frame.");
                    break;
                default:
                    await _inbox.Writer.WriteAsync(buf.AsMemory(0, n).ToArray(), ct);
                    break;
            }
        }
    }

    async Task CloseQuietlyAsync(ClientWebSocket ws, WebSocketCloseStatus status)
    {
        if (ws.State is not (WebSocketState.Open or WebSocketState.CloseReceived)) return;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await ws.CloseOutputAsync(status, null, cts.Token); }
        catch (Exception e) when (e is OperationCanceledException or WebSocketException)
        {
            _log.LogDebug("Close incomplete: {Message}", e.Message);
            ws.Abort();
        }
    }

    void SetState(RelayState s)
    {
        lock (_stateGate)
        {
            if (_state == s) return;
            _state = s;
        }
        try { StateChanged?.Invoke(s); }
        catch (Exception e) { _log.LogError(e, "StateChanged handler threw."); } // a faulty subscriber must not kill the connection loop
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        var ws = _ws;
        if (ws is not null && await _sendLock.WaitAsync(TimeSpan.FromSeconds(1)))
        {
            try { await CloseQuietlyAsync(ws, WebSocketCloseStatus.NormalClosure); } // lets the peer see a clean leave
            finally { _sendLock.Release(); }
        }
        _cts.Cancel();
        if (_loop is not null)
        {
            try { await _loop; }
            catch (Exception e) { _log.LogError(e, "Relay client loop faulted."); }
        }
        _inbox.Writer.TryComplete();
        _cts.Dispose();
    }
}
