using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace MwbPlus.Relay;

public static class RoomId
{
    public const int Length = 43; // base64url of 32 bytes, no padding
    static readonly byte[] Info = Encoding.ASCII.GetBytes("mwbplus-room-v1");
    static readonly byte[] KdfSalt = Encoding.ASCII.GetBytes("mwbplus-kdf-v1");
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<byte[]>> Masters = new();

    /// <summary>Same stretched master as the audio session keys (PBKDF2-HMAC-SHA512, 100k iterations, fixed salt). The room id is visible
    /// to the relay operator and on the wire, so without stretching it would allow offline guessing of the password-like key
    /// (upstream MWB also uses PBKDF2-SHA512 100k). Cached per process.</summary>
    static byte[] Master(byte[] key) => Masters.GetOrAdd(Convert.ToBase64String(key), _ => new Lazy<byte[]>(() =>
        Rfc2898DeriveBytes.Pbkdf2(key, KdfSalt, 100_000, HashAlgorithmName.SHA512, 32))).Value;

    /// <summary>HKDF-SHA256(ikm=PBKDF2 master of sharedKey, info="mwbplus-room-v1", 32 bytes) as base64url. Never a plain hash.</summary>
    public static string Derive(byte[] sharedKey)
    {
        ArgumentNullException.ThrowIfNull(sharedKey);
        if (sharedKey.Length == 0) throw new ArgumentException("Shared key must not be empty.", nameof(sharedKey));
        return Base64Url.EncodeToString(HKDF.DeriveKey(HashAlgorithmName.SHA256, Master(sharedKey), 32, salt: null, info: Info));
    }

    /// <summary>True only for canonical 43-char base64url encodings of 32 bytes.</summary>
    public static bool IsValid(string? id)
    {
        if (id is null || id.Length != Length) return false;
        Span<byte> raw = stackalloc byte[32];
        try
        {
            if (!Base64Url.TryDecodeFromChars(id, raw, out var written) || written != 32) return false;
        }
        catch (FormatException) { return false; } // illegal characters or non-zero trailing bits
        return string.Equals(Base64Url.EncodeToString(raw), id, StringComparison.Ordinal);
    }
}
