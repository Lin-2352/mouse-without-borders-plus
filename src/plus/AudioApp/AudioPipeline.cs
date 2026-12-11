using MwbPlus.Audio;
using MwbPlus.Relay;

namespace MwbPlus.AudioApp;

public sealed record StatusSnapshot(
    string Transport, bool PeerPresent, int Sent, int Received, int JitterMs, int Underruns, double LossPercent,
    int AuthFailures, int SendFailures, int PeerRestarts);

public static class StatusFormatter
{
    public static string Format(StatusSnapshot s)
    {
        var line = $"[{s.Transport}] peer={(s.PeerPresent ? "yes" : "no")} sent={s.Sent} recv={s.Received} jitter={s.JitterMs}ms underruns={s.Underruns} loss={s.LossPercent:0.0}%";
        if (s.AuthFailures > 0) line += $" AUTH-FAIL={s.AuthFailures} (wrong --key on one side?)";
        if (s.SendFailures > 0) line += $" send-errors={s.SendFailures}";
        if (s.PeerRestarts > 0) line += " PEER-RESTARTED (restart this side)";
        return line;
    }
}

/// <summary>Handshake over a transport, then a full-duplex <see cref="AudioSession"/> with its 10 ms playout loop.</summary>
public sealed class AudioPipeline : IAsyncDisposable
{
    readonly string _transportName;
    readonly Func<bool> _peerPresent;
    readonly CancellationTokenSource _cts = new();
    readonly Task _playout;

    public AudioSession Session { get; }
    public HandshakeLink Link { get; }
    public bool IsInitiator { get; }

    AudioPipeline(AudioSession s, HandshakeLink l, bool initiator, string name, Func<bool> peerPresent)
    {
        (Session, Link, IsInitiator, _transportName, _peerPresent) = (s, l, initiator, name, peerPresent);
        _playout = Task.Run(async () =>
        {
            try { await s.RunPlayoutAsync(_cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested) { }
        });
    }

    /// <exception cref="AudioSessionException">capture endpoint equals render endpoint (checked before any network traffic)</exception>
    /// <exception cref="HandshakeException">the peer never answered, or the transport failed</exception>
    public static async Task<AudioPipeline> StartAsync(
        string key, IFrameTransport transport, string transportName, Func<bool> peerPresent,
        IAudioCaptureSource? capture, IAudioRenderSink? sink, string? renderEndpointId,
        TimeSpan handshakeRetry, TimeSpan handshakeTimeout, CancellationToken ct)
    {
        var renderId = renderEndpointId ?? sink?.EndpointId;
        if (capture != null && renderId != null && string.Equals(capture.EndpointId, renderId, StringComparison.OrdinalIgnoreCase))
            throw new AudioSessionException($"echo guard: refusing to capture render endpoint '{renderId}'");

        var link = new HandshakeLink(transport, handshakeRetry, handshakeTimeout) { DeliverInbound = sink != null };
        HandshakeResult hs;
        try { hs = await link.EstablishAsync(ct).ConfigureAwait(false); }
        catch { await link.DisposeAsync().ConfigureAwait(false); throw; }

        // Machine ids only label the two key directions; roles are the stable, collision-free choice.
        var o = new AudioSessionOptions(key, hs.IsInitiator ? 1u : 2u, hs.IsInitiator ? 2u : 1u, hs.IsInitiator, hs.LocalSalt, hs.PeerSalt, renderId);
        var session = new AudioSession(o, link, new SystemClock(), capture, sink);
        session.Start();
        return new AudioPipeline(session, link, hs.IsInitiator, transportName, peerPresent);
    }

    public StatusSnapshot Snapshot()
    {
        var j = Session.Jitter;
        int played = Session.FramesPlayed, lost = j.Lost;
        return new(_transportName, _peerPresent(), Session.FramesSent, Math.Max(0, played - lost),
            j.Depth * AudioFormat.FrameMs, j.Underruns, played == 0 ? 0 : Math.Min(100.0, lost * 100.0 / played),
            Session.AuthFailures, Link.SendFailures, Link.PeerRestarts);
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        Session.Dispose();
        await _playout.ConfigureAwait(false);
        await Link.DisposeAsync().ConfigureAwait(false);
    }
}
