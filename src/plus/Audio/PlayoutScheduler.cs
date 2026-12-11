namespace MwbPlus.Audio;

/// <summary>
/// Calls tick once per due frame. A PeriodicTimer(10 ms) fires at ~15.6 ms steps on Windows and merges missed ticks,
/// so frames are counted from a monotonic clock instead and caught up (bounded) after each coarse wake-up.
/// </summary>
public static class PlayoutScheduler
{
    public const int MaxCatchUpFrames = 5;

    public static async Task RunAsync(Action tick, Func<long> now, long ticksPerSecond, Func<int, CancellationToken, Task> delayMs, CancellationToken ct)
    {
        long frame = ticksPerSecond * AudioFormat.FrameMs / 1000;
        long next = now() + frame;
        while (!ct.IsCancellationRequested)
        {
            long t = now();
            for (int n = 0; next <= t && n < MaxCatchUpFrames; n++) { tick(); next += frame; }
            if (next <= t) next = t + frame; // stalled for more than the catch-up bound: drop the backlog and resync
            int wait = (int)Math.Clamp((next - t) * 1000 / ticksPerSecond, 1, 5);
            try { await delayMs(wait, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }
}
