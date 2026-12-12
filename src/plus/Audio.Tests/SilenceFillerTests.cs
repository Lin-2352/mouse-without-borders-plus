using MwbPlus.Audio;
using Xunit;

namespace MwbPlus.Audio.Tests;

public class SilenceFillerTests
{
    static readonly byte[] SaltA = Enumerable.Repeat((byte)7, 16).ToArray(), SaltB = Enumerable.Repeat((byte)9, 16).ToArray();

    // Drives sender and receiver on a fake 10 ms clock; the capture goes silent for silenceMs in the middle.
    static AudioSession RunWithGap(bool fill, int silenceMs)
    {
        var clock = new FakeClock();
        var la = new Link(); var lb = new Link { Peer = la }; la.Peer = lb;
        var cap = new FakeCapture("x"); var sink = new FakeSink("y");
        using var a = new AudioSession(new("AbCdEfGh12345678", 1, 2, true, SaltA, SaltB), la, clock, cap, null);
        var b = new AudioSession(new("AbCdEfGh12345678", 2, 1, false, SaltB, SaltA), lb, clock, null, sink);
        var filler = new SilenceFiller(clock, cap.Push);
        a.Start(); b.Start();
        void Step(bool real, int i)
        {
            if (real) { filler.NoteRealFrame(); cap.Push(Pcm.Sine(440, i)); }
            clock.Advance(10);
            if (fill) filler.Tick();
            b.Tick();
        }
        for (int i = 0; i < 50; i++) Step(true, i);
        for (int i = 0; i < silenceMs / 10; i++) Step(false, i);
        for (int i = 0; i < 50; i++) Step(true, i);
        return b;
    }

    [Fact]
    public void SilenceGapWithoutFillerCausesUnderruns() => Assert.True(RunWithGap(false, 500).Jitter.Underruns > 0);

    [Fact]
    public void SilenceGapOf500MsWithFillerUnderrunsOnlyAtItsStartAndKeepsPlaying()
    {
        var b = RunWithGap(true, 500);
        // One underrun at the gap's start: the receiver holds less than IdleMs of audio. None later, none on resume.
        Assert.Equal(1, b.Jitter.Underruns);
        Assert.Equal(0, b.DecodeErrors);
        // After IdleMs the filler's silent frames keep the receiver playing for the rest of the gap.
        int unfilled = RunWithGap(false, 500).FramesPlayed;
        Assert.True(b.FramesPlayed >= unfilled + (500 - SilenceFiller.IdleMs) / 10 - 5, $"played {b.FramesPlayed}, without filler {unfilled}");
    }

    [Fact]
    public void LoopbackBurstsOfFiveFramesEvery50MsAreNotFilledWithSilence()
    {
        // WasapiLoopbackCapture (100 ms buffer) hands over ~5 frames at once about every 50 ms.
        var clock = new FakeClock(); var silent = 0;
        var f = new SilenceFiller(clock, _ => silent++);
        for (int t = 0; t < 2000; t += 10)
        {
            if (t % 50 == 0) for (int i = 0; i < 5; i++) f.NoteRealFrame();
            clock.Advance(10); f.Tick();
        }
        Assert.Equal(0, silent);
    }

    [Fact]
    public void CatchesUpAfterTimerStallButNotUnbounded()
    {
        var clock = new FakeClock(); var n = 0;
        var f = new SilenceFiller(clock, _ => n++);
        f.NoteRealFrame();
        clock.Advance(SilenceFiller.IdleMs); f.Tick(); Assert.Equal(1, n);
        clock.Advance(30); f.Tick(); Assert.Equal(4, n);      // 3 frames owed after a 30 ms timer stall
        clock.Advance(5000); f.Tick(); Assert.True(n <= 4 + 11); // long stall: bounded burst, not 500 frames
    }
}
