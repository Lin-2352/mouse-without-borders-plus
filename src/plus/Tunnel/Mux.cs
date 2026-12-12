using System.Buffers.Binary;
using MwbPlus.Audio;

namespace MwbPlus.Tunnel;

/// <summary>Ready: key confirmation (body: 1 = "I already hear you"). Credit: flow-control window grant in bytes.</summary>
public enum MuxOp : byte { Open = 1, Data = 2, Close = 3, Reset = 4, Credit = 5, Ready = 6 }

/// <summary>Value is the port (Open), granted bytes (Credit) or heard flag (Ready); Body is the Data bytes.</summary>
public readonly record struct MuxFrame(MuxOp Op, uint StreamId, uint Value, ReadOnlyMemory<byte> Body);

/// <summary>Mux frame: op(1) streamId(4 BE) body. Carried as the plaintext of a sealed FrameType.Control frame.</summary>
public static class Mux
{
    public const int HeaderSize = 5;
    const int TagSize = 16;
    /// <summary>Largest Data body that still fits one sealed frame: 1400 - 16 (GCM tag) - 5 = 1379.</summary>
    public const int MaxData = AudioFrame.MaxPayload - TagSize - HeaderSize;

    public static byte[] Open(uint id, ushort port) { var b = Header(MuxOp.Open, id, 2); BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(HeaderSize), port); return b; }
    public static byte[] Close(uint id) => Header(MuxOp.Close, id, 0);
    public static byte[] Reset(uint id) => Header(MuxOp.Reset, id, 0);
    public static byte[] Ready(bool heard) { var b = Header(MuxOp.Ready, 0, 1); b[HeaderSize] = heard ? (byte)1 : (byte)0; return b; }
    public static byte[] Credit(uint id, uint bytes) { var b = Header(MuxOp.Credit, id, 4); BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(HeaderSize), bytes); return b; }

    public static byte[] Data(uint id, ReadOnlySpan<byte> data)
    {
        if (data.Length is 0 or > MaxData) throw new ArgumentException($"data must be 1..{MaxData} bytes", nameof(data));
        var b = Header(MuxOp.Data, id, data.Length);
        data.CopyTo(b.AsSpan(HeaderSize));
        return b;
    }

    static byte[] Header(MuxOp op, uint id, int bodyLength)
    {
        var b = new byte[HeaderSize + bodyLength];
        b[0] = (byte)op;
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(1), id);
        return b;
    }

    /// <summary>Strict parse of untrusted plaintext; false (never throws) for any unknown op or wrong body length.</summary>
    public static bool TryDecode(ReadOnlySpan<byte> p, out MuxFrame f)
    {
        f = default;
        if (p.Length < HeaderSize) return false;
        var op = (MuxOp)p[0];
        uint id = BinaryPrimitives.ReadUInt32BigEndian(p[1..]);
        var body = p[HeaderSize..];
        switch (op)
        {
            case MuxOp.Open when body.Length == 2 && BinaryPrimitives.ReadUInt16BigEndian(body) != 0:
                f = new(op, id, BinaryPrimitives.ReadUInt16BigEndian(body), default); return true;
            case MuxOp.Data when body.Length is > 0 and <= MaxData:
                f = new(op, id, 0, body.ToArray()); return true;
            case MuxOp.Close or MuxOp.Reset when body.Length == 0:
                f = new(op, id, 0, default); return true;
            case MuxOp.Credit when body.Length == 4 && BinaryPrimitives.ReadUInt32BigEndian(body) != 0:
                f = new(op, id, BinaryPrimitives.ReadUInt32BigEndian(body), default); return true;
            case MuxOp.Ready when body.Length == 1 && body[0] <= 1:
                f = new(op, id, body[0], default); return true;
            default: return false;
        }
    }
}
