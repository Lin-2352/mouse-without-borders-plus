using MwbPlus.Audio;
using Xunit;

namespace MwbPlus.Audio.Tests;

public class PlayoutSchedulerTests
{
    [Fact]
    public async Task OneFramePerElapsedFrameEvenWhenWakeupsAre16Ms()
    {
        long t = 0; int ticks = 0;
        using var cts = new CancellationTokenSource();
        await PlayoutScheduler.RunAsync(() => ticks++, () => t, 1000, (_, _) =>
        {
            t += 16; // Windows-like coarse timer
            if (t >= 3000) cts.Cancel();
            return Task.CompletedTask;
        }, cts.Token);
        Assert.InRange(ticks, 295, 300);
    }

    [Fact]
    public async Task CatchUpIsBoundedAndResyncsAfterALongStall()
    {
        long t = 0; int ticks = 0, wake = 0;
        using var cts = new CancellationTokenSource();
        await PlayoutScheduler.RunAsync(() => ticks++, () => t, 1000, (_, _) =>
        {
            t += wake++ == 0 ? 10_000 : 10;
            if (wake == 1) { Assert.Equal(0, ticks); }
            if (wake == 2) { Assert.Equal(PlayoutScheduler.MaxCatchUpFrames, ticks); cts.Cancel(); }
            return Task.CompletedTask;
        }, cts.Token);
    }
}
