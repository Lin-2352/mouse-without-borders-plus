using System.Diagnostics;
using System.Security.Cryptography;
using MwbPlus.Audio;
using MwbPlus.Relay;

namespace MwbPlus.AudioApp;

public sealed class HandshakeException(string message) : Exception(message);

public sealed record HandshakeResult(byte[] LocalSalt, byte[] PeerSalt, bool IsInitiator);

/// <summary>Runs the AudioFrame handshake (one random salt per side, retried until answered) over any <see cref="IFrameTransport"/>,
/// then presents the same link as an <see cref="IAudioTransport"/> for <see cref="AudioSession"/>. The side with the
/// lexicographically smaller salt is the initiator; identical salts mean our own packet was reflected and are ignored.</summary>
public sealed class HandshakeLink : IAudioTransport, IAsyncDisposable
{
    readonly IFrameTransport _t;
    readonly TimeSpan _retry, _timeout;
    readonly byte[] _salt = RandomNumberGenerator.GetBytes(Handshake.SaltSize);
    readonly byte[] _hello;
    readonly CancellationTokenSource _cts = new();
    readonly TaskCompletionSource<HandshakeResult> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly object _gate = new();
    byte[]? _peerSalt;
    long _lastReplyTs = -1; // Stopwatch timestamp of the last reply; -1 = never (TickCount64's 15.6 ms steps could skip a hello)
    Task? _pump;

    public int SendFailures, PeerRestarts, DroppedBeforeHandshake;
    public volatile string? LastSendError;
    /// <summary>When false, inbound audio is discarded (send-only mode has no render path to drain a jitter buffer).</summary>
    public bool DeliverInbound { get; set; } = true;
    public event Action<byte[]>? PacketReceived;
    public event Action<string>? Diagnostic;

    public HandshakeLink(IFrameTransport transport, TimeSpan retryInterval, TimeSpan timeout)
    {
        if (retryInterval <= TimeSpan.Zero || timeout < retryInterval) throw new ArgumentException("timeout must be >= retry interval > 0");
        (_t, _retry, _timeout) = (transport, retryInterval, timeout);
        _hello = Handshake.Serialize(_salt);
    }

    public async Task<HandshakeResult> EstablishAsync(CancellationToken ct)
    {
        _pump = Task.Run(PumpAsync);
        var sw = Stopwatch.StartNew();
        string? lastErr = null;
        while (true)
        {
            try { await _t.SendAsync(_hello, ct).ConfigureAwait(false); }
            catch (InvalidOperationException e) { lastErr = e.Message; } // e.g. relay not connected yet; retried below
            var remaining = _timeout - sw.Elapsed;
            if (remaining <= TimeSpan.Zero)
                throw new HandshakeException($"no handshake answer from the peer within {_timeout.TotalSeconds:0.#} s"
                    + (lastErr != null ? $" (last send error: {lastErr})" : "")
                    + "; check address/port, firewall, that the other side is running, and that it uses the same transport");
            var tick = Task.Delay(remaining < _retry ? remaining : _retry, ct);
            if (await Task.WhenAny(_done.Task, tick).ConfigureAwait(false) == _done.Task) return await _done.Task.ConfigureAwait(false);
            await tick.ConfigureAwait(false); // surfaces cancellation
        }
    }

    async Task PumpAsync()
    {
        try
        {
            await foreach (var m in _t.ReceiveAsync(_cts.Token).ConfigureAwait(false)) OnMessage(m);
            _done.TrySetException(new HandshakeException("transport closed before the handshake completed"));
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested) { }
        catch (Exception e)
        {
            _done.TrySetException(new HandshakeException($"transport failed: {e.Message}"));
            Diagnostic?.Invoke($"transport receive failed: {e.Message}");
        }
    }

    void OnMessage(ReadOnlyMemory<byte> m)
    {
        if (Handshake.TryParse(m.Span, out var salt)) { OnHandshake(salt); return; }
        if (!_done.Task.IsCompletedSuccessfully) { Interlocked.Increment(ref DroppedBeforeHandshake); return; }
        if (DeliverInbound) PacketReceived?.Invoke(m.ToArray());
    }

    void OnHandshake(byte[] salt)
    {
        if (salt.AsSpan().SequenceEqual(_salt)) { Diagnostic?.Invoke("ignored a reflected handshake (our own salt)"); return; }
        bool known, restarted = false;
        lock (_gate)
        {
            known = _peerSalt != null;
            if (!known) _peerSalt = salt;
            else restarted = !salt.AsSpan().SequenceEqual(_peerSalt);
        }
        if (restarted)
        {
            Interlocked.Increment(ref PeerRestarts);
            Diagnostic?.Invoke("peer sent a different session salt (it restarted); restart this side too to re-establish");
            return;
        }
        // The peer may have missed our hello, so answer, but at most once per retry interval: both sides answering every
        // hello would bounce replies back and forth forever (and trip the relay's rate limit).
        long now = System.Diagnostics.Stopwatch.GetTimestamp(), last = Interlocked.Read(ref _lastReplyTs);
        if ((last < 0 || System.Diagnostics.Stopwatch.GetElapsedTime(last, now) >= _retry) && Interlocked.CompareExchange(ref _lastReplyTs, now, last) == last) _ = ReplyAsync();
        if (!known) _done.TrySetResult(new HandshakeResult(_salt, salt, _salt.AsSpan().SequenceCompareTo(salt) < 0));
    }

    async Task ReplyAsync()
    {
        try { await _t.SendAsync(_hello, _cts.Token).ConfigureAwait(false); }
        catch (Exception e) when (e is not OperationCanceledException) { Diagnostic?.Invoke($"handshake reply failed: {e.Message}"); }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested) { }
    }

    public void Send(byte[] packet)
    {
        var t = _t.SendAsync(packet, _cts.Token);
        if (t.IsCompletedSuccessfully) return;
        _ = t.ContinueWith(x =>
        {
            if (x.IsCanceled) return;
            Interlocked.Increment(ref SendFailures);
            LastSendError = x.Exception!.GetBaseException().Message;
        }, TaskContinuationOptions.NotOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously);
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        if (_pump != null) await _pump.ConfigureAwait(false);
    }
}
