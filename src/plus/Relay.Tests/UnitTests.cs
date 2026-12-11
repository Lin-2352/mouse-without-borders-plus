using System.Security.Cryptography;
using System.Text;
using MwbPlus.Relay;
using Xunit;

namespace MwbPlus.Relay.Tests;

public class RoomIdTests
{
    [Fact]
    public void Derive_MatchesRfc5869HkdfSha256()
    {
        var ikm = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        // Independent HKDF: salt = 32 zero bytes, one output block T1 = HMAC(PRK, info || 0x01).
        var prk = HMACSHA256.HashData(new byte[32], ikm);
        var t1 = HMACSHA256.HashData(prk, Encoding.ASCII.GetBytes("mwbplus-room-v1").Append((byte)1).ToArray());
        var expected = Convert.ToBase64String(t1).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        Assert.Equal(expected, RoomId.Derive(ikm));
        Assert.NotEqual(Convert.ToBase64String(SHA256.HashData(ikm)).TrimEnd('='), RoomId.Derive(ikm));
    }

    [Fact]
    public void Derive_Is43CharsValidAndKeyDependent()
    {
        var a = RoomId.Derive(new byte[] { 1, 2, 3 });
        Assert.Equal(43, a.Length);
        Assert.True(RoomId.IsValid(a));
        Assert.NotEqual(a, RoomId.Derive(new byte[] { 1, 2, 4 }));
    }

    [Fact]
    public void Derive_RejectsEmptyKey() => Assert.Throws<ArgumentException>(() => RoomId.Derive(Array.Empty<byte>()));

    [Theory]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")] // 44 chars
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA+")]  // not base64url
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]  // padding
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAB")]  // non-canonical trailing bits
    public void IsValid_RejectsBadIds(string id) => Assert.False(RoomId.IsValid(id));
}

public class TokenBucketTests
{
    [Fact]
    public void AllowsBurstThenRefillsAtRate()
    {
        long now = 0; // ms
        var b = new TokenBucket(ratePerSecond: 10, burst: 3, nowMs: () => now);
        Assert.True(b.TryTake());
        Assert.True(b.TryTake());
        Assert.True(b.TryTake());
        Assert.False(b.TryTake());
        now = 100; // 1 token
        Assert.True(b.TryTake());
        Assert.False(b.TryTake());
        now = 100_000; // refill capped at burst
        Assert.True(b.TryTake()); Assert.True(b.TryTake()); Assert.True(b.TryTake());
        Assert.False(b.TryTake());
    }
}
