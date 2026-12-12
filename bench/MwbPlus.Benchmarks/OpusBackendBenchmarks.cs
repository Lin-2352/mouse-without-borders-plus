using BenchmarkDotNet.Attributes;
using MwbPlus.Audio;

namespace MwbPlus.Benchmarks;

/// <summary>Managed (Concentus) vs native (Rust cdylib, libopus) Opus in one process, plus the bare FFI call. Needs mwbplus_native.dll (built from src/rust); throws loudly if missing.</summary>
[MemoryDiagnoser]
public class OpusBackendBenchmarks
{
    short[] _pcm = null!;
    byte[] _packetManaged = null!, _packetNative = null!;
    OpusFrameEncoder _encM = null!, _encN = null!;
    OpusFrameDecoder _decM = null!, _decN = null!;

    [GlobalSetup]
    public void Setup()
    {
        _pcm = new short[AudioFormat.FrameSamples];
        for (int i = 0; i < AudioFormat.SamplesPerChannel; i++)
        {
            var s = (short)(12000 * Math.Sin(2 * Math.PI * 440 * i / AudioFormat.SampleRate));
            _pcm[2 * i] = s; _pcm[2 * i + 1] = s;
        }
        _encM = new OpusFrameEncoder(backend: OpusBackend.Managed);
        _encN = new OpusFrameEncoder(backend: OpusBackend.Native);
        _decM = new OpusFrameDecoder(OpusBackend.Managed);
        _decN = new OpusFrameDecoder(OpusBackend.Native);
        for (int i = 0; i < 20; i++) { _packetManaged = _encM.Encode(_pcm); _packetNative = _encN.Encode(_pcm); }
        _decM.Decode(_packetManaged);
        _decN.Decode(_packetNative);
    }

    [Benchmark] public int NativeNoop() => NativeOpus.mwb_noop();
    [Benchmark] public byte[] EncodeManaged() => _encM.Encode(_pcm);
    [Benchmark] public byte[] EncodeNative() => _encN.Encode(_pcm);
    [Benchmark] public short[] DecodeManaged() => _decM.Decode(_packetManaged);
    [Benchmark] public short[] DecodeNative() => _decN.Decode(_packetNative);
    [Benchmark] public short[] ConcealManaged() => _decM.Conceal();
    [Benchmark] public short[] ConcealNative() => _decN.Conceal();
}
