using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace MwbPlus.Audio;

public enum OpenResult { Ok, Malformed, Replay, AuthFailed }

public static class SessionKeys
{
    static readonly byte[] InfoPrefix = Encoding.ASCII.GetBytes("mwbplus-audio-v1");
    static readonly byte[] KdfSalt = Encoding.ASCII.GetBytes("mwbplus-kdf-v1");
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<byte[]>> Masters = new();

    /// <summary>PBKDF2-HMAC-SHA512(key, "mwbplus-kdf-v1", 100000, 32). The security key is a human-typed password, so plain HKDF would
    /// let an eavesdropper guess it offline at hash speed; stretching makes each guess cost 100k iterations (upstream MWB also uses
    /// PBKDF2-SHA512 100k). Cached per process: sessions derive several keys and must not pay this per call or per frame.</summary>
    static byte[] Master(string securityKey) => Masters.GetOrAdd(securityKey, k => new Lazy<byte[]>(() =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(k), KdfSalt, 100_000, HashAlgorithmName.SHA512, 32))).Value;

    /// <summary>HKDF-SHA256(ikm = stretched master of the UTF-8 shared key, info = prefix||sender||receiver||dir||saltA||saltB) -> 32-byte AES key.
    /// saltA is the initiator's salt, saltB the responder's, so both peers derive identical keys.</summary>
    public static byte[] Derive(string securityKey, uint senderId, uint receiverId, byte direction, byte[] saltA, byte[] saltB)
    {
        ArgumentException.ThrowIfNullOrEmpty(securityKey);
        if (saltA is not { Length: Handshake.SaltSize } || saltB is not { Length: Handshake.SaltSize })
            throw new ArgumentException("session salts must be 16 bytes");
        var info = new byte[InfoPrefix.Length + 4 + 4 + 1 + 32];
        InfoPrefix.CopyTo(info, 0);
        int o = InfoPrefix.Length;
        BinaryPrimitives.WriteUInt32BigEndian(info.AsSpan(o), senderId);
        BinaryPrimitives.WriteUInt32BigEndian(info.AsSpan(o + 4), receiverId);
        info[o + 8] = direction;
        saltA.CopyTo(info, o + 9);
        saltB.CopyTo(info, o + 25);
        return HKDF.DeriveKey(HashAlgorithmName.SHA256, Master(securityKey), 32, salt: null, info: info);
    }
}

/// <summary>Encrypts frames with AES-256-GCM; nonce = direction(1) 0 0 0 seq(8 BE). One sealer per key.</summary>
public sealed class FrameSealer : IDisposable
{
    const int Tag = 16;
    readonly AesGcm _aes;
    readonly byte _direction;
    long _next = -1; // seq counter (ulong semantic; 2^63 frames is unreachable)

    public FrameSealer(byte[] key, byte direction) { _aes = new AesGcm(key, Tag); _direction = direction; }

    public static void WriteNonce(Span<byte> nonce, byte direction, ulong seq)
    {
        nonce.Clear();
        nonce[0] = direction;
        BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], seq);
    }

    public byte[] Seal(FrameType type, uint timestamp, ReadOnlySpan<byte> plaintext)
    {
        if (plaintext.Length + Tag > AudioFrame.MaxPayload) throw new ArgumentException("payload too large", nameof(plaintext));
        ulong seq = (ulong)Interlocked.Increment(ref _next);
        var wire = new byte[AudioFrame.HeaderSize + plaintext.Length + Tag];
        AudioFrame.WriteHeader(wire, AudioFrame.CurrentVersion, type, seq, timestamp);
        Span<byte> nonce = stackalloc byte[12];
        WriteNonce(nonce, _direction, seq);
        _aes.Encrypt(nonce, plaintext, wire.AsSpan(AudioFrame.HeaderSize, plaintext.Length),
            wire.AsSpan(AudioFrame.HeaderSize + plaintext.Length, Tag), wire.AsSpan(0, AudioFrame.HeaderSize));
        return wire;
    }

    public void Dispose() => _aes.Dispose();
}

/// <summary>Decrypts frames and enforces a 1024-frame replay window. The window only advances after authentication.</summary>
public sealed class FrameOpener : IDisposable
{
    public const int Window = 1024;
    const int Tag = 16;
    readonly AesGcm _aes;
    readonly byte _direction;
    readonly bool[] _seen = new bool[Window];
    readonly object _lock = new();
    ulong _max;
    bool _any;

    public FrameOpener(byte[] key, byte direction) { _aes = new AesGcm(key, Tag); _direction = direction; }

    public OpenResult TryOpen(ReadOnlySpan<byte> wire, out AudioFrame plain)
    {
        plain = default;
        if (!AudioFrame.TryParse(wire, out var f) || f.Payload.Length < Tag) return OpenResult.Malformed;
        lock (_lock) { if (IsReplay(f.Seq)) return OpenResult.Replay; }

        var ct = f.Payload.Span[..^Tag];
        var pt = new byte[ct.Length];
        Span<byte> nonce = stackalloc byte[12];
        FrameSealer.WriteNonce(nonce, _direction, f.Seq);
        try { _aes.Decrypt(nonce, ct, f.Payload.Span[^Tag..], pt, wire[..AudioFrame.HeaderSize]); }
        catch (CryptographicException) { return OpenResult.AuthFailed; }

        lock (_lock)
        {
            if (IsReplay(f.Seq)) return OpenResult.Replay; // lost a race with a duplicate
            if (!_any || f.Seq > _max)
            {
                ulong gap = _any ? f.Seq - _max : Window;
                if (gap >= Window) Array.Clear(_seen);
                else for (ulong s = _max + 1; s <= f.Seq; s++) _seen[s % Window] = false;
                _max = f.Seq; _any = true;
            }
            _seen[f.Seq % Window] = true;
        }
        plain = f with { Payload = pt };
        return OpenResult.Ok;
    }

    bool IsReplay(ulong seq) => _any && (seq <= _max) && (_max - seq >= Window || _seen[seq % Window]);

    public void Dispose() => _aes.Dispose();
}
