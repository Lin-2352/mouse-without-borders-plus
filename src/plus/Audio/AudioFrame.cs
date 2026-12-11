using System.Buffers.Binary;

namespace MwbPlus.Audio;

public enum FrameType : byte { Audio = 0, Control = 1 }

/// <summary>Wire frame: ver(1) type(1) seq(8 BE) timestamp(4 BE) payload. The header is the AEAD associated data.</summary>
public readonly record struct AudioFrame(byte Version, FrameType Type, ulong Seq, uint Timestamp, ReadOnlyMemory<byte> Payload)
{
    public const byte CurrentVersion = 1;
    public const int HeaderSize = 14;
    public const int MaxPayload = 1400;

    public byte[] Serialize()
    {
        if (Payload.Length > MaxPayload) throw new ArgumentException("payload too large", nameof(Payload));
        var b = new byte[HeaderSize + Payload.Length];
        WriteHeader(b, Version, Type, Seq, Timestamp);
        Payload.Span.CopyTo(b.AsSpan(HeaderSize));
        return b;
    }

    internal static void WriteHeader(Span<byte> h, byte version, FrameType type, ulong seq, uint ts)
    {
        h[0] = version;
        h[1] = (byte)type;
        BinaryPrimitives.WriteUInt64BigEndian(h[2..], seq);
        BinaryPrimitives.WriteUInt32BigEndian(h[10..], ts);
    }

    /// <summary>Strict parse; returns false (never throws) for anything malformed. Copies the payload.</summary>
    public static bool TryParse(ReadOnlySpan<byte> wire, out AudioFrame frame)
    {
        frame = default;
        if (wire.Length < HeaderSize || wire.Length > HeaderSize + MaxPayload) return false;
        if (wire[0] != CurrentVersion || wire[1] > (byte)FrameType.Control) return false;
        frame = new AudioFrame(wire[0], (FrameType)wire[1],
            BinaryPrimitives.ReadUInt64BigEndian(wire[2..]), BinaryPrimitives.ReadUInt32BigEndian(wire[10..]),
            wire[HeaderSize..].ToArray());
        return true;
    }
}

/// <summary>Handshake message carrying one peer's random 16-byte session salt: "MWBA" ver(1) salt(16).</summary>
public static class Handshake
{
    public const int SaltSize = 16;
    static readonly byte[] Magic = "MWBA"u8.ToArray();
    public const int Size = 4 + 1 + SaltSize;

    public static byte[] Serialize(ReadOnlySpan<byte> salt)
    {
        if (salt.Length != SaltSize) throw new ArgumentException("salt must be 16 bytes", nameof(salt));
        var b = new byte[Size];
        Magic.CopyTo(b, 0);
        b[4] = AudioFrame.CurrentVersion;
        salt.CopyTo(b.AsSpan(5));
        return b;
    }

    public static bool TryParse(ReadOnlySpan<byte> wire, out byte[] salt)
    {
        salt = [];
        if (wire.Length != Size || !wire[..4].SequenceEqual(Magic) || wire[4] != AudioFrame.CurrentVersion) return false;
        salt = wire[5..].ToArray();
        return true;
    }
}
