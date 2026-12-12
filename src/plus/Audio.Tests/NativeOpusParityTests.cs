using MwbPlus.Audio;
using Xunit;

namespace MwbPlus.Audio.Tests;

/// <summary>Needs mwbplus_native.dll: cd src/rust &amp;&amp; CMAKE_GENERATOR=Ninja cargo build --release -p mwbplus-native. Missing DLL fails these tests loudly.</summary>
public unsafe class NativeOpusParityTests
{
    static double BestSnrDb(List<short> input, List<short> output)
    {
        // Opus adds codec delay: search the lag (samples/channel) that maximizes SNR over the settled second half.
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
        return best;
    }

    static double RoundTrip(OpusBackend encBackend, OpusBackend decBackend)
    {
        var enc = new OpusFrameEncoder(96000, 10, encBackend); var dec = new OpusFrameDecoder(decBackend);
        var input = new List<short>(); var output = new List<short>();
        for (int i = 0; i < 100; i++)
        {
            var pcm = Pcm.Sine(440, i);
            input.AddRange(pcm); output.AddRange(dec.Decode(enc.Encode(pcm)));
        }
        return BestSnrDb(input, output);
    }

    [Fact]
    public void Native_RoundTrip_SnrAbove20dB()
    {
        double snr = RoundTrip(OpusBackend.Native, OpusBackend.Native);
        Assert.True(snr >= 20, $"SNR {snr:F1} dB");
    }

    [Fact]
    public void CrossDecode_ManagedEncodedNativeDecoded()
    {
        double snr = RoundTrip(OpusBackend.Managed, OpusBackend.Native);
        Assert.True(snr >= 15, $"SNR {snr:F1} dB");
    }

    [Fact]
    public void CrossDecode_NativeEncodedManagedDecoded()
    {
        double snr = RoundTrip(OpusBackend.Native, OpusBackend.Managed);
        Assert.True(snr >= 15, $"SNR {snr:F1} dB");
    }

    [Fact]
    public void Native_Conceal_ReturnsFrame()
    {
        var enc = new OpusFrameEncoder(96000, 10, OpusBackend.Native); var dec = new OpusFrameDecoder(OpusBackend.Native);
        var packets = Enumerable.Range(0, 30).Select(i => enc.Encode(Pcm.Sine(440, i))).ToList();
        for (int i = 0; i < 20; i++) dec.Decode(packets[i]);
        var plc = dec.Conceal();
        Assert.Equal(AudioFormat.FrameSamples, plc.Length);
        Assert.Contains(plc, s => s != 0);
        Assert.Equal(AudioFormat.FrameSamples, dec.Conceal(packets[22]).Length);
        Assert.Equal(AudioFormat.FrameSamples, dec.Decode(packets[22]).Length);
    }

    [Fact]
    public void Native_BadHandle_ThrowsNotCrash()
    {
        var pcm = new short[960]; var pkt = new byte[1000];
        fixed (short* p = pcm) fixed (byte* o = pkt)
        {
            Assert.True(NativeOpus.mwb_opus_encode(IntPtr.Zero, p, 960, o, 1000, out _) < 0);
            Assert.True(NativeOpus.mwb_opus_decode(IntPtr.Zero, o, 10, 0, p, 960) < 0);
            // a decoder handle used as an encoder is rejected by the native magic tag
            Assert.Equal(0, NativeOpus.mwb_opus_dec_new(out var d));
            try { Assert.True(NativeOpus.mwb_opus_encode(d, p, 960, o, 1000, out _) < 0); }
            finally { NativeOpus.mwb_opus_dec_free(d); }
        }
        var enc = new OpusFrameEncoder(96000, 10, OpusBackend.Native);
        enc.Dispose();
        Assert.Throws<ObjectDisposedException>(() => enc.Encode(Pcm.Sine(440, 0)));
    }

    [Fact]
    public void Native_ZeroLength_Throws()
    {
        fixed (short* p = new short[960]) fixed (byte* o = new byte[1000])
        {
            Assert.Equal(0, NativeOpus.mwb_opus_enc_new(96000, 10, out var e));
            try
            {
                Assert.True(NativeOpus.mwb_opus_encode(e, p, 0, o, 1000, out _) < 0);
                Assert.True(NativeOpus.mwb_opus_encode(e, p, 960, o, 0, out _) < 0);
            }
            finally { NativeOpus.mwb_opus_enc_free(e); }
        }
        var enc = new OpusFrameEncoder(96000, 10, OpusBackend.Native);
        Assert.Throws<ArgumentException>(() => enc.Encode(ReadOnlySpan<short>.Empty));
        Assert.Throws<InvalidDataException>(() => new OpusFrameDecoder(OpusBackend.Native).Decode(new byte[] { 0xFF }));
    }

    [Fact]
    public void NativeSelected_DllMissing_ThrowsClearError()
    {
        var ex = Assert.Throws<DllNotFoundException>(() => NativeOpus.Locate(Path.Combine(Path.GetTempPath(), "nope", "mwbplus_native.dll")));
        Assert.Contains("cargo build --release -p mwbplus-native", ex.Message);
    }

    [Fact]
    public void Noop_MillionCalls()
    {
        for (int i = 0; i < 1_000_000; i++)
            if (NativeOpus.mwb_noop() != 0) Assert.Fail("mwb_noop != 0");
    }

    [Fact]
    public void BackendFromEnvironment_DefaultsToManaged()
    {
        Assert.Equal(OpusBackend.Managed, OpusBackends.Parse(null));
        Assert.Equal(OpusBackend.Managed, OpusBackends.Parse(""));
        Assert.Equal(OpusBackend.Native, OpusBackends.Parse("native"));
        Assert.Equal(OpusBackend.Native, OpusBackends.Parse("NATIVE"));
        Assert.Throws<ArgumentException>(() => OpusBackends.Parse("nativ"));
    }
}
