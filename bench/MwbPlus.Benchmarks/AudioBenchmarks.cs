using BenchmarkDotNet.Attributes;
using Concentus;
using MwbPlus.Audio;

namespace MwbPlus.Benchmarks;

[MemoryDiagnoser]
public class AudioBenchmarks
{
    byte[] _wire = null!, _salt = null!, _hs = null!, _packet = null!, _payload = null!;
    AudioFrame _frame;
    short[] _pcm = null!;
    OpusFrameEncoder _enc = null!;
    OpusFrameDecoder _dec = null!;
    JitterBuffer _jb = null!;
    ManualClock _clock = null!;
    ulong _seq;

    sealed class ManualClock : IClock { public double NowMs { get; set; } }

    /// <summary>The concrete Concentus encoder type (managed or native-backed), for the baseline doc.</summary>
    public static string EncoderType() => OpusCodecFactory.CreateEncoder(AudioFormat.SampleRate, AudioFormat.Channels,
        Concentus.Enums.OpusApplication.OPUS_APPLICATION_AUDIO).GetType().FullName ?? "?";

    [GlobalSetup]
    public void Setup()
    {
        _payload = new byte[300];
        Random.Shared.NextBytes(_payload);
        _frame = new AudioFrame(AudioFrame.CurrentVersion, FrameType.Audio, 42, 960, _payload);
        _wire = _frame.Serialize();
        _salt = new byte[Handshake.SaltSize];
        Random.Shared.NextBytes(_salt);
        _hs = Handshake.Serialize(_salt);

        _pcm = new short[AudioFormat.FrameSamples];
        for (int i = 0; i < AudioFormat.SamplesPerChannel; i++)
        {
            var s = (short)(12000 * Math.Sin(2 * Math.PI * 440 * i / AudioFormat.SampleRate));
            _pcm[2 * i] = s; _pcm[2 * i + 1] = s;
        }
        _enc = new OpusFrameEncoder();
        _dec = new OpusFrameDecoder();
        for (int i = 0; i < 20; i++) _packet = _enc.Encode(_pcm); // warm the codec state
        _dec.Decode(_packet);

        _clock = new ManualClock();
        _jb = new JitterBuffer(_clock);
    }

    [Benchmark] public byte[] FrameSerialize() => _frame.Serialize();
    [Benchmark] public bool FrameTryParse() => AudioFrame.TryParse(_wire, out _);
    [Benchmark] public byte[] HandshakeSerialize() => Handshake.Serialize(_salt);
    [Benchmark] public bool HandshakeTryParse() => Handshake.TryParse(_hs, out _);
    [Benchmark] public byte[] OpusEncode() => _enc.Encode(_pcm);
    [Benchmark] public short[] OpusDecode() => _dec.Decode(_packet);
    [Benchmark] public short[] OpusConceal() => _dec.Conceal();

    /// <summary>One 10 ms tick: a frame arrives, one is pulled. Clock advances 10 ms per op so the buffer primes and then plays.</summary>
    [Benchmark]
    public PullResult JitterPushPull()
    {
        _clock.NowMs += AudioFormat.FrameMs;
        _jb.Push(_seq++, _payload);
        return _jb.Pull();
    }
}
