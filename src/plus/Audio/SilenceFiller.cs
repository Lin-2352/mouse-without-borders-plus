namespace MwbPlus.Audio;

/// <summary>While a capture source is quiet (WASAPI loopback delivers nothing when nothing plays), emits ordinary
/// silent PCM frames on a 10 ms cadence once it has been quiet for IdleMs, so the receiver keeps playing through the gap
/// (it still underruns once at the gap's start, since it holds less than IdleMs of audio). Call NoteRealFrame for every
/// captured frame and Tick from a timer; both must run under the same lock as the emit callback.</summary>
public sealed class SilenceFiller(IClock clock, Action<short[]> emit)
{
    // Above loopback's delivery period: WasapiLoopbackCapture (100 ms buffer) hands over ~5 frames about every 50 ms.
    public const double IdleMs = 150, FrameMs = 10, MaxCatchUpMs = 100;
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
