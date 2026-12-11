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

/// <summary>Opus encoder: 48 kHz stereo, 10 ms frames, in-band FEC, CBR-ish 96 kbps.</summary>
public sealed class OpusFrameEncoder
{
    readonly IOpusEncoder _enc;

    public OpusFrameEncoder(int bitrate = 96000, int expectedLossPercent = 10)
    {
        if (bitrate is < 64000 or > 128000) throw new ArgumentOutOfRangeException(nameof(bitrate), "64-128 kbps");
        _enc = OpusCodecFactory.CreateEncoder(AudioFormat.SampleRate, AudioFormat.Channels, OpusApplication.OPUS_APPLICATION_AUDIO);
        _enc.Bitrate = bitrate;
        _enc.UseInbandFEC = true;
        _enc.PacketLossPercent = expectedLossPercent;
    }

    public byte[] Encode(ReadOnlySpan<short> pcm)
    {
        if (pcm.Length != AudioFormat.FrameSamples) throw new ArgumentException("expected 960 interleaved samples", nameof(pcm));
        Span<byte> buf = stackalloc byte[AudioFormat.MaxPacket];
        int n = _enc.Encode(pcm, AudioFormat.SamplesPerChannel, buf, buf.Length);
        return buf[..n].ToArray();
    }
}

public sealed class OpusFrameDecoder
{
    readonly IOpusDecoder _dec = OpusCodecFactory.CreateDecoder(AudioFormat.SampleRate, AudioFormat.Channels);

    /// <summary>Decodes a packet into 960 interleaved samples.</summary>
    public short[] Decode(ReadOnlySpan<byte> packet) => Run(packet, false);

    /// <summary>Packet loss concealment for a missing frame. If the following packet is known, recovers the lost frame from its FEC data.</summary>
    public short[] Conceal(ReadOnlySpan<byte> nextPacket = default) =>
        nextPacket.IsEmpty ? Run(ReadOnlySpan<byte>.Empty, false) : Run(nextPacket, true);

    short[] Run(ReadOnlySpan<byte> packet, bool fec)
    {
        var pcm = new short[AudioFormat.FrameSamples];
        int n = _dec.Decode(packet, pcm, AudioFormat.SamplesPerChannel, fec);
        if (n != AudioFormat.SamplesPerChannel) throw new InvalidDataException($"opus returned {n} samples per channel");
        return pcm;
    }
}
