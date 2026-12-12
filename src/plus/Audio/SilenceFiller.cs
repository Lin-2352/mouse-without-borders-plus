namespace MwbPlus.Audio;

/// <summary>While a capture source is quiet (WASAPI loopback delivers nothing when nothing plays), emits ordinary
/// silent PCM frames on a 10 ms cadence so the receiver's jitter buffer is not starved. Call NoteRealFrame for every
/// captured frame and Tick from a timer; both must run under the same lock as the emit callback.</summary>
public sealed class SilenceFiller(IClock clock, Action<short[]> emit)
{
    public const double IdleMs = 20, FrameMs = 10, MaxCatchUpMs = 100;
    double _lastRealMs = clock.NowMs, _nextMs;
    bool _silent;

    public void NoteRealFrame() { _lastRealMs = clock.NowMs; _silent = false; }

    public void Tick()
    {
        double now = clock.NowMs;
        if (now - _lastRealMs < IdleMs) return;
        if (!_silent || now - _nextMs > MaxCatchUpMs) { _silent = true; _nextMs = now; }   // bounded burst after a timer stall
        for (; _nextMs <= now; _nextMs += FrameMs) emit(new short[AudioFormat.FrameSamples]);
    }
}
