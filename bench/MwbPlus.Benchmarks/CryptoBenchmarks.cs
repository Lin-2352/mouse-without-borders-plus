using BenchmarkDotNet.Attributes;
using MwbPlus.Audio;
using MwbPlus.Relay;

namespace MwbPlus.Benchmarks;

[MemoryDiagnoser]
public class CryptoBenchmarks
{
    FrameSealer _sealer = null!;
    FrameOpener _opener = null!;
    byte[] _plain = null!;
    byte[] _key = null!;
    readonly byte[] _sharedKey = "bench-shared-key"u8.ToArray();

    [GlobalSetup]
    public void Setup()
    {
        _key = new byte[32];
        Random.Shared.NextBytes(_key);
        _plain = new byte[300];
        Random.Shared.NextBytes(_plain);
        _sealer = new FrameSealer(_key, 0);
        _opener = new FrameOpener(_key, 0);
        RoomId.Derive(_sharedKey); // prime the PBKDF2 cache: the benchmark measures the cached path
    }

    [GlobalCleanup]
    public void Cleanup() { _sealer.Dispose(); _opener.Dispose(); }

    [Benchmark] public byte[] Seal() => _sealer.Seal(FrameType.Audio, 960, _plain);

    const int Batch = 4096;
    byte[][] _sealed = null!;

    // Fresh sealer/opener per iteration: the replay window rejects reused sequence numbers, so each iteration opens a new batch of frames.
    [IterationSetup(Target = nameof(Open))]
    public void PrepareOpen()
    {
        using var sealer = new FrameSealer(_key, 0);
        _sealed = new byte[Batch][];
        for (int i = 0; i < Batch; i++) _sealed[i] = sealer.Seal(FrameType.Audio, 960, _plain);
        _opener.Dispose();
        _opener = new FrameOpener(_key, 0);
    }

    [Benchmark(OperationsPerInvoke = Batch)]
    public OpenResult Open()
    {
        var r = OpenResult.Ok;
        foreach (var w in _sealed) r = _opener.TryOpen(w, out _);
        return r;
    }

    [Benchmark] public string RoomIdDerive() => RoomId.Derive(_sharedKey);
}
