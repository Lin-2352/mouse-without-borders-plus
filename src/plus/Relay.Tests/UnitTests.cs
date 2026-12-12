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
        var key = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        // Key stretching (deliberate change): ikm is now the PBKDF2-HMAC-SHA512 master, not the raw key.
        var ikm = Rfc2898DeriveBytes.Pbkdf2(key, Encoding.ASCII.GetBytes("mwbplus-kdf-v1"), 100_000, HashAlgorithmName.SHA512, 32);
        // Independent HKDF: salt = 32 zero bytes, one output block T1 = HMAC(PRK, info || 0x01).
        var prk = HMACSHA256.HashData(new byte[32], ikm);
        var t1 = HMACSHA256.HashData(prk, Encoding.ASCII.GetBytes("mwbplus-room-v1").Append((byte)1).ToArray());
        var expected = Convert.ToBase64String(t1).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        Assert.Equal(expected, RoomId.Derive(key));
        Assert.NotEqual(Convert.ToBase64String(SHA256.HashData(key)).TrimEnd('='), RoomId.Derive(key));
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
    public void Derive_StretchedMasterIsCached()
    {
        var key = new byte[] { 9, 8, 7 };
        var first = RoomId.Derive(key); // pays the 100k iterations once
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 1000; i++) Assert.Equal(first, RoomId.Derive(key));
        Assert.True(sw.ElapsedMilliseconds < 1500, $"{sw.ElapsedMilliseconds} ms for 1000 derivations");
    }

    [Fact]
    public void PerIpCap_AcquireReleaseAreCounted()
    {
        var reg = new RoomRegistry(new RelayOptions { MaxConnectionsPerIp = 2 });
        Assert.True(reg.TryAcquireIp("1.1.1.1")); Assert.True(reg.TryAcquireIp("1.1.1.1"));
        Assert.False(reg.TryAcquireIp("1.1.1.1"));
        Assert.True(reg.TryAcquireIp("2.2.2.2"));
        reg.ReleaseIp("1.1.1.1");
        Assert.True(reg.TryAcquireIp("1.1.1.1"));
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

public class RelayOptionsTests
{
    [Fact]
    public void TrustForwardedFor_IsOffByDefault_AndNeedsValidProxies()
    {
        var o = new RelayOptions();
        Assert.False(o.TrustForwardedFor);
        o.Validate();
        Assert.Throws<InvalidOperationException>(() => new RelayOptions { TrustForwardedFor = true }.Validate());
        Assert.Throws<InvalidOperationException>(() => new RelayOptions { TrustedProxies = "10.0.0.1, nope" }.Validate());
        new RelayOptions { TrustForwardedFor = true, TrustedProxies = "10.0.0.1, ::1" }.Validate();
    }
}
