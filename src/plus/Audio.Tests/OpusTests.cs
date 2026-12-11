using MwbPlus.Audio;
using Xunit;

namespace MwbPlus.Audio.Tests;

public static class Pcm
{
    public static short[] Sine(double hz, int frameIndex, double amp = 12000)
    {
        var f = new short[AudioFormat.FrameSamples];
        for (int i = 0; i < AudioFormat.SamplesPerChannel; i++)
        {
            double t = (frameIndex * AudioFormat.SamplesPerChannel + i) / (double)AudioFormat.SampleRate;
            f[2 * i] = f[2 * i + 1] = (short)(amp * Math.Sin(2 * Math.PI * hz * t));
        }
        return f;
    }

    /// <summary>Normalized correlation of left channel with a sine of the given frequency (phase-insensitive).</summary>
    public static double ToneEnergy(IReadOnlyList<short> interleaved, double hz)
    {
        double re = 0, im = 0, tot = 0; int n = interleaved.Count / 2;
        for (int i = 0; i < n; i++)
        {
            double s = interleaved[2 * i], w = 2 * Math.PI * hz * i / AudioFormat.SampleRate;
            re += s * Math.Cos(w); im += s * Math.Sin(w); tot += s * s;
        }
        return tot == 0 ? 0 : 2 * (re * re + im * im) / ((double)n * tot);
    }
}

public class OpusTests
{
    [Fact]
    public void RoundTripSineHasHighSnr()
    {
        var enc = new OpusFrameEncoder(); var dec = new OpusFrameDecoder();
        var input = new List<short>(); var output = new List<short>();
        for (int i = 0; i < 100; i++)
        {
            var pcm = Pcm.Sine(440, i);
            input.AddRange(pcm); output.AddRange(dec.Decode(enc.Encode(pcm)));
        }
        // Opus adds codec delay: search the lag (in samples/channel) that maximizes SNR over the settled second half.
        double best = double.MinValue;
        for (int lag = 0; lag < 600; lag++)
        {
            double sig = 0, err = 0;
            for (int i = 24000; i < 46000; i++)
            {
                double x = input[2 * i], y = output[2 * (i + lag)];
                sig += x * x; err += (x - y) * (x - y);
            }
            best = Math.Max(best, 10 * Math.Log10(sig / Math.Max(err, 1)));
        }
        Assert.True(best > 15, $"SNR {best:F1} dB");
    }

    [Fact]
    public void PacketsAreSmallAndWithinBitrate()
    {
        var enc = new OpusFrameEncoder(96000);
        var p = enc.Encode(Pcm.Sine(440, 0));
        Assert.InRange(p.Length, 1, 1000);
        Assert.Throws<ArgumentOutOfRangeException>(() => new OpusFrameEncoder(32000));
    }

    [Fact]
    public void PlcAndFecProduceFullFramesAfterLoss()
    {
        var enc = new OpusFrameEncoder(); var dec = new OpusFrameDecoder();
        var packets = Enumerable.Range(0, 30).Select(i => enc.Encode(Pcm.Sine(440, i))).ToList();
        for (int i = 0; i < 20; i++) dec.Decode(packets[i]);
        var plc = dec.Conceal();                 // frame 20 lost, no next packet yet
        Assert.Equal(AudioFormat.FrameSamples, plc.Length);
        Assert.Contains(plc, s => s != 0);       // concealment continues the tone, not silence
        var fec = dec.Conceal(packets[22]);      // frame 21 lost, recover from 22's FEC
        Assert.Equal(AudioFormat.FrameSamples, fec.Length);
        Assert.Equal(AudioFormat.FrameSamples, dec.Decode(packets[22]).Length);
    }

    [Fact]
    public void WrongSizeInputRejected() =>
        Assert.Throws<ArgumentException>(() => new OpusFrameEncoder().Encode(new short[100]));

    [Fact]
    public void GarbagePacketThrowsControlledException()
    {
        var dec = new OpusFrameDecoder();
        var rng = new Random(5);
        for (int i = 0; i < 500; i++)
        {
            var b = new byte[rng.Next(1, 200)]; rng.NextBytes(b);
            try { dec.Decode(b); } catch (Exception e) when (e is Concentus.OpusException or InvalidDataException or ArgumentException) { }
        }
    }
}
