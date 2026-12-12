using System.Security.Cryptography;
using BenchmarkDotNet.Attributes;
using MouseWithoutBorders.Core;

namespace MwbPlus.Benchmarks;

/// <summary>Upstream MWB internals (via InternalsVisibleTo).</summary>
[MemoryDiagnoser]
public class MwbBenchmarks
{
    DATA _pkg = null!;
    byte[] _wire = null!;

    [GlobalSetup]
    public void Setup()
    {
        _pkg = new DATA { Type = PackageType.Mouse, Id = 7, Src = (ID)1, Des = (ID)2 };
        _wire = _pkg.Bytes;
    }

    [Benchmark] public byte[] PackageBuild() => _pkg.Bytes;
    [Benchmark] public int PackageParse() => new DATA(_wire).Id;
}

/// <summary>Encryption has static state (AES provider, key) set once in setup. Measures one connection's worth: header exchange,
/// PBKDF2-SHA512 100k key derivation per direction, AES-CBC write, then read back. PBKDF2 dominates, so this is a per-connection cost.</summary>
[MemoryDiagnoser]
public class MwbEncryptionBenchmarks
{
    byte[] _small = null!, _big = null!;

    [Params(32, 64)] public int Size;

    [GlobalSetup]
    public void Setup()
    {
        Encryption.MyKey = "bench-pairing-key-0123456789";
        Encryption.InitEncryption();
        _small = new byte[32];
        _big = new byte[64];
        Random.Shared.NextBytes(_small);
        Random.Shared.NextBytes(_big);
    }

    [Benchmark]
    public byte[] EncryptedStreamRoundTrip()
    {
        var data = Size == 32 ? _small : _big;
        var sink = new MemoryStream();
        var enc = (CryptoStream)Encryption.GetEncryptedStream(sink);
        enc.Write(data, 0, data.Length);
        enc.FlushFinalBlock();
        var dec = Encryption.GetDecryptedStream(new MemoryStream(sink.ToArray()));
        var back = new byte[data.Length];
        dec.ReadExactly(back);
        return back;
    }
}
