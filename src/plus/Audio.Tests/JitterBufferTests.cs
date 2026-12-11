using MwbPlus.Audio;
using Xunit;

namespace MwbPlus.Audio.Tests;

public sealed class FakeClock : IClock
{
    public double NowMs { get; private set; }
    public void Advance(double ms) => NowMs += ms;
}

public class JitterBufferTests
{
    static byte[] P(int i) => [(byte)i];

    [Fact]
    public void PrimesThenPlaysInOrder()
    {
        var c = new FakeClock(); var j = new JitterBuffer(c);
        j.Push(0, P(0)); j.Push(1, P(1));
        Assert.Equal(PullKind.Empty, j.Pull().Kind);    // still priming
        c.Advance(20);
        var r = j.Pull();
        Assert.Equal(PullKind.Packet, r.Kind); Assert.Equal(P(0), r.Payload);
        Assert.Equal(P(1), j.Pull().Payload);
        Assert.Equal(0, j.Underruns);
    }

    [Fact]
    public void ReordersOutOfOrderArrivals()
    {
        var c = new FakeClock(); var j = new JitterBuffer(c);
        j.Push(1, P(1)); j.Push(0, P(0)); j.Push(2, P(2));
        c.Advance(25);
        Assert.Equal([P(0), P(1), P(2)], new[] { j.Pull().Payload, j.Pull().Payload, j.Pull().Payload });
    }

    [Fact]
    public void GapReportsLossWithFecPayloadThenContinues()
    {
        var c = new FakeClock(); var j = new JitterBuffer(c);
        j.Push(0, P(0)); j.Push(2, P(2)); j.Push(3, P(3));
        c.Advance(25);
        j.Pull();
        var lost = j.Pull();
        Assert.Equal(PullKind.Lost, lost.Kind);
        Assert.Equal(P(2), lost.NextPayload);
        Assert.Equal(P(2), j.Pull().Payload);
        Assert.Equal(1, j.Lost);
    }

    [Fact]
    public void LatePacketDroppedAndCounted()
    {
        var c = new FakeClock(); var j = new JitterBuffer(c);
        j.Push(0, P(0)); j.Push(2, P(2));
        c.Advance(25);
        j.Pull(); j.Pull();                // 0, then 1 lost
        j.Push(1, P(1));                   // arrives after its slot was played
        Assert.Equal(1, j.LateDrops);
        Assert.Equal(PullKind.Packet, j.Pull().Kind); // 2
        j.Push(2, P(2));
        Assert.Equal(2, j.LateDrops);
    }

    [Fact]
    public void DuplicateCounted()
    {
        var j = new JitterBuffer(new FakeClock());
        j.Push(5, P(5)); j.Push(5, P(5));
        Assert.Equal(1, j.DuplicateDrops);
        Assert.Equal(1, j.Depth);
    }

    [Fact]
    public void UnderrunCountedOnceThenReprimes()
    {
        var c = new FakeClock(); var j = new JitterBuffer(c);
        j.Push(0, P(0)); c.Advance(25);
        Assert.Equal(PullKind.Packet, j.Pull().Kind);
        Assert.Equal(PullKind.Empty, j.Pull().Kind);
        Assert.Equal(PullKind.Empty, j.Pull().Kind);
        Assert.Equal(1, j.Underruns);
        j.Push(1, P(1));
        Assert.Equal(PullKind.Empty, j.Pull().Kind);   // re-priming
        c.Advance(25);
        Assert.Equal(P(1), j.Pull().Payload);
    }

    [Fact]
    public void OverrunDropsOldest()
    {
        var c = new FakeClock(); var j = new JitterBuffer(c);
        for (int i = 0; i < 20; i++) j.Push((ulong)i, P(i)); // 200 ms burst, limit is 60-80 ms
        Assert.True(j.Overruns > 0);
        Assert.True(j.Depth * 10 <= JitterBuffer.MaxTargetMs + 40);
        c.Advance(25);
        Assert.Equal(PullKind.Packet, j.Pull().Kind);
        j.Push(0, P(0));
        Assert.Equal(1, j.LateDrops);
    }

    [Fact]
    public void TargetAdaptsWithinBounds()
    {
        var c = new FakeClock(); var j = new JitterBuffer(c);
        Assert.Equal(20, j.TargetMs);
        for (int i = 0; i < 200; i++)    // steady 10 ms cadence: no jitter
        { j.Push((ulong)i, P(i)); c.Advance(10); j.Pull(); }
        Assert.Equal(20, j.TargetMs, 1);
        var rng = new Random(3);
        for (int i = 200; i < 600; i++)  // heavy jitter
        { c.Advance(rng.Next(0, 40)); j.Push((ulong)i, P(i)); j.Pull(); }
        Assert.InRange(j.TargetMs, 20.5, 40);
    }

    [Fact]
    public void SilenceGapDoesNotPinJitterEstimateAtTheCap()
    {
        var c = new FakeClock(); var j = new JitterBuffer(c);
        j.Push(0, P(0)); c.Advance(25);
        j.Pull(); j.Pull();                 // packet, then underrun: re-prime
        c.Advance(5000);                    // loopback silence
        j.Push(1, P(1));
        Assert.Equal(20, j.TargetMs, 1);
    }
}
