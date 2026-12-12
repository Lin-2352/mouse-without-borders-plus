using Concentus;
using Concentus.Enums;

namespace MwbPlus.Audio;

public static class AudioFormat
{
    public const int SampleRate = 48000;
    public const int Channels = 2;
    public const int FrameMs = 10;
    public const int SamplesPerChannel = SampleRate * FrameMs / 1000; // 480
    public const int FrameSamples = SamplesPerChannel * Channels;      // 960 interleaved shorts
    public const int MaxPacket = 1000;
}

/// <summary>Managed = Concentus (default). Native = Rust libopus cdylib, opt-in; a missing DLL throws, it never falls back.</summary>
public enum OpusBackend { Managed, Native }

public static class OpusBackends
{
    /// <summary>MWBPLUS_OPUS=native selects Native; unset or empty is Managed; anything else is an error.</summary>
    public static OpusBackend Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        null or "" or "managed" => OpusBackend.Managed,
        "native" => OpusBackend.Native,
        _ => throw new ArgumentException($"MWBPLUS_OPUS must be 'managed' or 'native', got '{value}'"),
    };

    public static OpusBackend FromEnvironment() => Parse(Environment.GetEnvironmentVariable("MWBPLUS_OPUS"));
}

/// <summary>Opus encoder: 48 kHz stereo, 10 ms frames, in-band FEC, CBR-ish 96 kbps. Not thread-safe (managed or native backend):
/// an instance must be used by one thread at a time, including Dispose.</summary>
public sealed class OpusFrameEncoder : IDisposable
{
    readonly IOpusEncoder? _enc;
    readonly NativeOpus.Encoder? _native;

    public OpusFrameEncoder(int bitrate = 96000, int expectedLossPercent = 10, OpusBackend? backend = null)
    {
        if (bitrate is < 64000 or > 128000) throw new ArgumentOutOfRangeException(nameof(bitrate), "64-128 kbps");
        if ((backend ?? OpusBackends.FromEnvironment()) == OpusBackend.Native)
        {
            _native = NativeOpus.Encoder.Create(bitrate, expectedLossPercent);
            return;
        }
        _enc = OpusCodecFactory.CreateEncoder(AudioFormat.SampleRate, AudioFormat.Channels, OpusApplication.OPUS_APPLICATION_AUDIO);
        _enc.Bitrate = bitrate;
        _enc.UseInbandFEC = true;
        _enc.PacketLossPercent = expectedLossPercent;
    }

    public byte[] Encode(ReadOnlySpan<short> pcm)
    {
        if (pcm.Length != AudioFormat.FrameSamples) throw new ArgumentException("expected 960 interleaved samples", nameof(pcm));
        if (_native is not null) return _native.Encode(pcm);
        Span<byte> buf = stackalloc byte[AudioFormat.MaxPacket];
        int n = _enc!.Encode(pcm, AudioFormat.SamplesPerChannel, buf, buf.Length);
        return buf[..n].ToArray();
    }

    public void Dispose() => _native?.Dispose();
}

/// <summary>Opus decoder matching <see cref="OpusFrameEncoder"/>. Not thread-safe (managed or native backend):
/// an instance must be used by one thread at a time, including Dispose.</summary>
public sealed class OpusFrameDecoder : IDisposable
{
    readonly IOpusDecoder? _dec;
    readonly NativeOpus.Decoder? _native;

    public OpusFrameDecoder(OpusBackend? backend = null)
    {
        if ((backend ?? OpusBackends.FromEnvironment()) == OpusBackend.Native) _native = NativeOpus.Decoder.Create();
        else _dec = OpusCodecFactory.CreateDecoder(AudioFormat.SampleRate, AudioFormat.Channels);
    }

    public void Dispose() => _native?.Dispose();

    /// <summary>Decodes a packet into 960 interleaved samples.</summary>
    public short[] Decode(ReadOnlySpan<byte> packet) => Run(packet, false);

    /// <summary>Packet loss concealment for a missing frame. If the following packet is known, recovers the lost frame from its FEC data.</summary>
    public short[] Conceal(ReadOnlySpan<byte> nextPacket = default) =>
        nextPacket.IsEmpty ? Run(ReadOnlySpan<byte>.Empty, false) : Run(nextPacket, true);

    short[] Run(ReadOnlySpan<byte> packet, bool fec)
    {
        var pcm = new short[AudioFormat.FrameSamples];
        int n = _native is not null ? _native.Decode(packet, fec, pcm) : _dec!.Decode(packet, pcm, AudioFormat.SamplesPerChannel, fec);
        if (n != AudioFormat.SamplesPerChannel) throw new InvalidDataException($"opus returned {n} samples per channel");
        return pcm;
    }
}
