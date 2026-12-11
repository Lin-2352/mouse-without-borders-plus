using System.Security.Cryptography;
using MwbPlus.Audio;
using Xunit;

namespace MwbPlus.Audio.Tests;

public class CryptoAndFrameTests
{
    static readonly byte[] SaltA = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
    static readonly byte[] SaltB = Enumerable.Range(101, 16).Select(i => (byte)i).ToArray();
    const string Key = "AbCdEfGh12345678";

    static (FrameSealer, FrameOpener) Pair(string sendKey = Key, string recvKey = Key, byte[]? saltB = null)
    {
        var s = new FrameSealer(SessionKeys.Derive(sendKey, 1, 2, 0, SaltA, SaltB), 0);
        var o = new FrameOpener(SessionKeys.Derive(recvKey, 1, 2, 0, SaltA, saltB ?? SaltB), 0);
        return (s, o);
    }

    [Fact]
    public void RoundTrip()
    {
        var (s, o) = Pair();
        var wire = s.Seal(FrameType.Audio, 960, new byte[] { 1, 2, 3 });
        Assert.Equal(OpenResult.Ok, o.TryOpen(wire, out var f));
        Assert.Equal(new byte[] { 1, 2, 3 }, f.Payload.ToArray());
        Assert.Equal(0UL, f.Seq);
        Assert.Equal(960u, f.Timestamp);
    }

    [Theory]
    [InlineData(0)]   // version
    [InlineData(2)]   // seq (AAD)
    [InlineData(10)]  // timestamp (AAD)
    [InlineData(AudioFrame.HeaderSize + 1)] // ciphertext
    public void TamperRejected(int index)
    {
        var (s, o) = Pair();
        var wire = s.Seal(FrameType.Audio, 0, new byte[32]);
        wire[index] ^= 1;
        Assert.NotEqual(OpenResult.Ok, o.TryOpen(wire, out _));
    }

    [Fact]
    public void WrongKeyRejected()
    {
        var (s, o) = Pair(recvKey: "AbCdEfGh1234567X");
        Assert.Equal(OpenResult.AuthFailed, o.TryOpen(s.Seal(FrameType.Audio, 0, new byte[8]), out _));
    }

    [Fact]
    public void WrongSessionSaltRejected()
    {
        var (s, o) = Pair(saltB: new byte[16]);
        Assert.Equal(OpenResult.AuthFailed, o.TryOpen(s.Seal(FrameType.Audio, 0, new byte[8]), out _));
    }

    [Fact]
    public void ReplayAndOldRejected()
    {
        var (s, o) = Pair();
        var first = s.Seal(FrameType.Audio, 0, new byte[4]);
        Assert.Equal(OpenResult.Ok, o.TryOpen(first, out _));
        Assert.Equal(OpenResult.Replay, o.TryOpen(first, out _));
        var wires = Enumerable.Range(0, 1100).Select(_ => s.Seal(FrameType.Audio, 0, new byte[4])).ToList();
        Assert.Equal(OpenResult.Ok, o.TryOpen(wires[^1], out _));
        Assert.Equal(OpenResult.Replay, o.TryOpen(wires[0], out _));      // 1100 behind > window
        Assert.Equal(OpenResult.Ok, o.TryOpen(wires[^100], out _));        // inside window, reordered
        Assert.Equal(OpenResult.Replay, o.TryOpen(wires[^100], out _));
    }

    [Fact]
    public void ForgedHighSeqDoesNotAdvanceWindow()
    {
        var (s, o) = Pair();
        var good = s.Seal(FrameType.Audio, 0, new byte[4]);
        var forged = (byte[])good.Clone();
        forged[2] = 0xFF; forged[3] = 0xFF; // seq huge but unauthenticated
        Assert.Equal(OpenResult.AuthFailed, o.TryOpen(forged, out _));
        Assert.Equal(OpenResult.Ok, o.TryOpen(good, out _));
    }

    [Fact]
    public void KeysDistinctPerDirectionSessionAndPeer()
    {
        var k = SessionKeys.Derive(Key, 1, 2, 0, SaltA, SaltB);
        Assert.Equal(32, k.Length);
        Assert.Equal(k, SessionKeys.Derive(Key, 1, 2, 0, SaltA, SaltB));
        var others = new[]
        {
            SessionKeys.Derive(Key, 2, 1, 1, SaltA, SaltB),                 // reverse direction
            SessionKeys.Derive(Key, 1, 2, 1, SaltA, SaltB),                 // direction byte only
            SessionKeys.Derive(Key, 2, 1, 0, SaltA, SaltB),                 // ids swapped only
            SessionKeys.Derive(Key, 1, 2, 0, new byte[16], SaltB),          // new session salt A
            SessionKeys.Derive(Key, 1, 2, 0, SaltA, new byte[16]),          // new session salt B
            SessionKeys.Derive(Key, 1, 3, 0, SaltA, SaltB),                 // other peer
        };
        foreach (var o in others) Assert.NotEqual(k, o);
        Assert.Equal(others.Length, others.Select(Convert.ToHexString).Distinct().Count());
    }

    [Fact]
    public void BadSaltLengthThrows() =>
        Assert.Throws<ArgumentException>(() => SessionKeys.Derive(Key, 1, 2, 0, new byte[15], SaltB));

    [Fact]
    public void NonceUniqueOverMillionFramesAndAcrossDirections()
    {
        var seen = new HashSet<(ulong, ulong)>();
        Span<byte> n = stackalloc byte[12];
        for (ulong seq = 0; seq < 1_000_000; seq++)
            foreach (byte dir in new byte[] { 0, 1 })
            {
                FrameSealer.WriteNonce(n, dir, seq);
                Assert.True(seen.Add((BitConverter.ToUInt64(n), BitConverter.ToUInt32(n[8..]))));
            }
        Assert.Equal(2_000_000, seen.Count);
    }

    [Fact]
    public void SealerSequenceIsMonotonic()
    {
        var (s, _) = Pair();
        for (ulong i = 0; i < 5; i++)
            Assert.True(AudioFrame.TryParse(s.Seal(FrameType.Audio, 0, new byte[1]), out var f) && f.Seq == i);
    }

    [Fact]
    public void ControlFramesRoundTrip()
    {
        var (s, o) = Pair();
        Assert.Equal(OpenResult.Ok, o.TryOpen(s.Seal(FrameType.Control, 7, new byte[] { 9 }), out var f));
        Assert.Equal(FrameType.Control, f.Type);
    }

    [Fact]
    public void OversizedPayloadRefusedBySealer()
    {
        var (s, _) = Pair();
        Assert.Throws<ArgumentException>(() => s.Seal(FrameType.Audio, 0, new byte[AudioFrame.MaxPayload + 1]));
    }

    [Fact]
    public void ParseRejectsMalformed()
    {
        Assert.False(AudioFrame.TryParse(ReadOnlySpan<byte>.Empty, out _));
        Assert.False(AudioFrame.TryParse(new byte[AudioFrame.HeaderSize - 1], out _));
        var ok = new AudioFrame(1, FrameType.Audio, 5, 6, new byte[] { 1 }).Serialize();
        Assert.True(AudioFrame.TryParse(ok, out _));
        var badVer = (byte[])ok.Clone(); badVer[0] = 9;
        Assert.False(AudioFrame.TryParse(badVer, out _));
        var badType = (byte[])ok.Clone(); badType[1] = 7;
        Assert.False(AudioFrame.TryParse(badType, out _));
        Assert.False(AudioFrame.TryParse(new byte[AudioFrame.HeaderSize + AudioFrame.MaxPayload + 1].Select((_, i) => i == 0 ? (byte)1 : (byte)0).ToArray(), out _));
    }

    [Fact]
    public void FuzzNeverThrows()
    {
        var rng = new Random(1234);
        var (_, o) = Pair();
        for (int i = 0; i < 20000; i++)
        {
            var b = new byte[rng.Next(0, 2000)];
            rng.NextBytes(b);
            if (b.Length > 0 && i % 2 == 0) b[0] = 1;
            if (b.Length > 1 && i % 4 == 0) b[1] = (byte)rng.Next(0, 2);
            AudioFrame.TryParse(b, out _);
            Assert.NotEqual(OpenResult.Ok, o.TryOpen(b, out _));
            Handshake.TryParse(b, out _);
        }
    }

    [Fact]
    public void HandshakeRoundTripAndStrict()
    {
        var wire = Handshake.Serialize(SaltA);
        Assert.True(Handshake.TryParse(wire, out var salt));
        Assert.Equal(SaltA, salt);
        Assert.False(Handshake.TryParse(wire.AsSpan(0, wire.Length - 1), out _));
        var bad = (byte[])wire.Clone(); bad[0] ^= 0xFF;
        Assert.False(Handshake.TryParse(bad, out _));
    }

    [Fact]
    public void SessionKeyIsHkdfOfPbkdf2MasterAndDeterministic()
    {
        var master = Rfc2898DeriveBytes.Pbkdf2(System.Text.Encoding.UTF8.GetBytes(Key), System.Text.Encoding.ASCII.GetBytes("mwbplus-kdf-v1"),
            100_000, HashAlgorithmName.SHA512, 32);
        var info = new List<byte>(System.Text.Encoding.ASCII.GetBytes("mwbplus-audio-v1"));
        info.AddRange(new byte[] { 0, 0, 0, 1, 0, 0, 0, 2, 0 }); info.AddRange(SaltA); info.AddRange(SaltB);
        var expected = HKDF.DeriveKey(HashAlgorithmName.SHA256, master, 32, salt: null, info: info.ToArray());
        Assert.Equal(expected, SessionKeys.Derive(Key, 1, 2, 0, SaltA, SaltB));
        Assert.Equal(expected, SessionKeys.Derive(Key, 1, 2, 0, SaltA, SaltB));
    }

    [Fact]
    public void StretchedMasterIsCachedNotRecomputedPerCall()
    {
        SessionKeys.Derive(Key, 1, 2, 0, SaltA, SaltB); // warm: pays the 100k iterations once
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 1000; i++) SessionKeys.Derive(Key, 1, 2, 0, SaltA, SaltB);
        Assert.True(sw.ElapsedMilliseconds < 1500, $"{sw.ElapsedMilliseconds} ms for 1000 derivations");
    }
}
