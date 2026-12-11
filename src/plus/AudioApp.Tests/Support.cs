using System.Collections.Concurrent;
using MwbPlus.Audio;

namespace MwbPlus.AudioApp.Tests;

sealed class FakeCapture(string id) : IAudioCaptureSource
{
    public string EndpointId { get; } = id;
    public event Action<short[]>? FrameAvailable;
    public void Start() { }
    public void Stop() { }
    public void Push(short[] f) => FrameAvailable?.Invoke(f);
    public void Dispose() { }

    /// <summary>Feeds a sine in real time (10 ms per frame) until cancelled.</summary>
    public Task PumpSineAsync(double hz, CancellationToken ct) => Task.Run(async () =>
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(10));
        for (int i = 0; await timer.WaitForNextTickAsync(ct).ConfigureAwait(false); i++) Push(Sine(hz, i));
    }, ct).ContinueWith(_ => { }, TaskContinuationOptions.OnlyOnCanceled);

    public static short[] Sine(double hz, int frameIndex)
    {
        var f = new short[AudioFormat.FrameSamples];
        for (int i = 0; i < AudioFormat.SamplesPerChannel; i++)
        {
            double t = (frameIndex * AudioFormat.SamplesPerChannel + i) / (double)AudioFormat.SampleRate;
            f[2 * i] = f[2 * i + 1] = (short)(12000 * Math.Sin(2 * Math.PI * hz * t));
        }
        return f;
    }
}

sealed class FakeSink(string id) : IAudioRenderSink
{
    readonly ConcurrentQueue<short[]> _frames = new();
    public string EndpointId { get; } = id;
    public int FrameCount => _frames.Count;
    public void Start() { }
    public void Write(short[] f) => _frames.Enqueue(f);
    public void Dispose() { }

    /// <summary>Normalized correlation of the left channel with a sine of <paramref name="hz"/> (phase-insensitive).</summary>
    public double ToneEnergy(double hz)
    {
        var s = _frames.SelectMany(f => f.Where((_, i) => i % 2 == 0)).ToArray();
        if (s.Length == 0) return 0;
        double re = 0, im = 0, e = 0;
        for (int n = 0; n < s.Length; n++)
        {
            double w = 2 * Math.PI * hz * n / AudioFormat.SampleRate;
            re += s[n] * Math.Cos(w); im += s[n] * Math.Sin(w); e += (double)s[n] * s[n];
        }
        return e == 0 ? 0 : 2 * (re * re + im * im) / (s.Length * e);
    }
}

static class Wait
{
    public static async Task UntilAsync(Func<bool> cond, int timeoutMs = 8000, string? what = null)
    {
        var end = Environment.TickCount64 + timeoutMs;
        while (!cond())
        {
            if (Environment.TickCount64 > end) throw new TimeoutException($"timed out waiting for {what ?? "condition"}");
            await Task.Delay(20);
        }
    }
}
