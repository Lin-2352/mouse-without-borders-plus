using MwbPlus.Audio;
using Xunit;

namespace MwbPlus.Audio.Tests;

sealed class FakeCapture(string id) : IAudioCaptureSource
{
    public string EndpointId { get; } = id;
    public event Action<short[]>? FrameAvailable;
    public bool Started;
    public void Start() => Started = true;
    public void Stop() => Started = false;
    public void Push(short[] f) => FrameAvailable?.Invoke(f);
    public void Dispose() { }
}

sealed class FakeSink(string id) : IAudioRenderSink
{
    public string EndpointId { get; } = id;
    public List<short> Samples { get; } = [];
    public void Start() { }
    public void Write(short[] f) => Samples.AddRange(f);
    public void Dispose() { }
}

/// <summary>In-memory datagram link; the Tap lets a test drop, duplicate or reflect packets.</summary>
sealed class Link : IAudioTransport
{
    public Link? Peer;
    public Func<byte[], IEnumerable<byte[]>> Tap = p => [p];
    public event Action<byte[]>? PacketReceived;
    public void Send(byte[] packet) { foreach (var p in Tap(packet)) Peer!.PacketReceived?.Invoke(p); }
}

public class AudioSessionTests
{
    const string Key = "AbCdEfGh12345678";
    static readonly byte[] SaltA = Enumerable.Repeat((byte)7, 16).ToArray(), SaltB = Enumerable.Repeat((byte)9, 16).ToArray();

    static AudioSessionOptions Opt(bool initiator, string? render = null, string key = Key) =>
        initiator ? new(key, 1, 2, true, SaltA, SaltB, render) : new(key, 2, 1, false, SaltB, SaltA, render);

    [Fact]
    public void BothDirectionsPlaySimultaneouslyWithIndependentKeys()
    {
        var clock = new FakeClock();
        Link la = new(), lb = new() { Peer = la }; la.Peer = lb;
        FakeCapture capA = new("speakersA"), capB = new("speakersB");
        FakeSink sinkA = new("cableA"), sinkB = new("cableB");
        using var a = new AudioSession(Opt(true), la, clock, capA, sinkA);
        using var b = new AudioSession(Opt(false), lb, clock, capB, sinkB);
        a.Start(); b.Start();

        for (int i = 0; i < 100; i++)
        {
            capA.Push(Pcm.Sine(440, i)); capB.Push(Pcm.Sine(1000, i));
            clock.Advance(10); a.Tick(); b.Tick();
        }

        Assert.True(a.FramesPlayed >= 90 && b.FramesPlayed >= 90, $"{a.FramesPlayed}/{b.FramesPlayed}");
        Assert.Equal(0, a.AuthFailures + b.AuthFailures);
        Assert.True(Pcm.ToneEnergy(sinkB.Samples, 440) > 0.9);   // B hears A's tone only
        Assert.True(Pcm.ToneEnergy(sinkB.Samples, 1000) < 0.05);
        Assert.True(Pcm.ToneEnergy(sinkA.Samples, 1000) > 0.9);
        Assert.True(Pcm.ToneEnergy(sinkA.Samples, 440) < 0.05);
    }

    [Fact]
    public void ReflectedPacketsFailAuthenticationBecauseKeysAreIndependent()
    {
        var clock = new FakeClock();
        var l = new Link(); l.Peer = l;                       // everything A sends comes straight back to A
        var cap = new FakeCapture("x"); var sink = new FakeSink("y");
        using var a = new AudioSession(Opt(true), l, clock, cap, sink);
        a.Start();
        for (int i = 0; i < 10; i++) { cap.Push(Pcm.Sine(440, i)); clock.Advance(10); a.Tick(); }
        Assert.Equal(10, a.AuthFailures);
        Assert.Empty(sink.Samples);
    }

    [Fact]
    public void WrongSharedKeyPlaysNothing()
    {
        var clock = new FakeClock();
        Link la = new(), lb = new() { Peer = la }; la.Peer = lb;
        var cap = new FakeCapture("x"); var sink = new FakeSink("y");
        using var a = new AudioSession(Opt(true), la, clock, cap, null);
        using var b = new AudioSession(Opt(false, key: "ZZZZZZZZZZZZZZZZ"), lb, clock, null, sink);
        a.Start(); b.Start();
        for (int i = 0; i < 10; i++) { cap.Push(Pcm.Sine(440, i)); clock.Advance(10); b.Tick(); }
        Assert.Equal(10, b.AuthFailures);
        Assert.Empty(sink.Samples);
    }

    [Fact]
    public void LossAndDuplicatesAreConcealedAndCounted()
    {
        var clock = new FakeClock();
        Link la = new(), lb = new() { Peer = la }; la.Peer = lb;
        int n = 0;
        la.Tap = p => (n++ % 10) switch { 4 => [], 7 => [p, p], _ => [p] };   // drop 1 in 10, duplicate another
        var cap = new FakeCapture("x"); var sink = new FakeSink("y");
        using var a = new AudioSession(Opt(true), la, clock, cap, null);
        using var b = new AudioSession(Opt(false), lb, clock, null, sink);
        a.Start(); b.Start();
        for (int i = 0; i < 100; i++) { cap.Push(Pcm.Sine(440, i)); clock.Advance(10); b.Tick(); }
        Assert.Equal(10, b.Jitter.Lost);
        Assert.Equal(10, b.ReplayDrops);
        Assert.True(b.FramesPlayed >= 95);
        Assert.Equal(0, b.DecodeErrors);
    }

    [Fact]
    public void EchoGuardRefusesCapturingTheRenderEndpoint()
    {
        var l = new Link();
        var ex = Assert.Throws<AudioSessionException>(() =>
            new AudioSession(Opt(true, render: "CABLE-1"), l, new FakeClock(), new FakeCapture("cable-1")));
        Assert.Contains("echo guard", ex.Message);
        // Sink endpoint also counts, without the explicit option.
        Assert.Throws<AudioSessionException>(() =>
            new AudioSession(Opt(true), l, new FakeClock(), new FakeCapture("E1"), new FakeSink("E1")));
        using var ok = new AudioSession(Opt(true, render: "CABLE-1"), l, new FakeClock(), new FakeCapture("speakers"));
    }

    [Fact]
    public void ControlFramesAreDeliveredAndGarbageIsReported()
    {
        var clock = new FakeClock();
        Link la = new(), lb = new() { Peer = la }; la.Peer = lb;
        using var a = new AudioSession(Opt(true), la, clock);
        using var b = new AudioSession(Opt(false), lb, clock);
        var diag = new List<string>(); b.Diagnostic += diag.Add;
        byte[]? got = null; b.ControlReceived += m => got = m.ToArray();
        a.Start(); b.Start();
        a.SendControl([1, 2, 3]);
        Assert.Equal(new byte[] { 1, 2, 3 }, got);
        la.Send(new byte[] { 1, 2, 3 });   // not sent through a, injected raw into b's receive path
        Assert.Equal(1, b.MalformedDrops);
        Assert.Single(diag);
    }
}
