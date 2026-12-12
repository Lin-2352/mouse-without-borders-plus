# Baseline benchmarks (C# hot paths)

Measured before any native port, on branch `rust-perf`. Task 5 re-runs the same classes with `--filter`.

## Machine and runtime

| Item | Value |
|---|---|
| CPU | 13th Gen Intel Core i9-13980HX 2.20 GHz, 24 cores / 32 logical |
| OS | Windows 11 10.0.26320 |
| .NET SDK / runtime | 11.0.100-rc.2.26504.105 / .NET 11.0.0-rc.2 (11.0.26.50505), X64 RyuJIT x86-64-v3 |
| BenchmarkDotNet | 0.15.8 (latest stable on nuget; 0.16.0-preview.* exists) |
| Project TFM | net11.0-windows10.0.26100.0 (inherited from the repo root `Directory.Build.props`; the MWB app reference needs it) |
| Relay under test | `src/plus/Relay` built Release, net10.0, run as a separate `dotnet MwbPlus.Relay.dll` process |

**Concentus encoder runtime type: `Concentus.Structs.OpusEncoder`** (the pure managed implementation, not a native libopus wrapper). The Opus comparison against native libopus is therefore valid (Review Focus 3 does not apply).

## Commands

```
dotnet build bench/MwbPlus.Benchmarks -c Release -warnaserror
dotnet run -c Release --project bench/MwbPlus.Benchmarks -- --smoke           # every benchmark executes once
dotnet run -c Release --project bench/MwbPlus.Benchmarks -- --short --filter "*"   # numbers below
dotnet run -c Release --project bench/MwbPlus.Benchmarks -- relay            # relay harness (add --smoke for a 1 s version)
```

Deviations to know about:

- **Short job.** A full default-job run was started and the harness estimated about 16 minutes (limit 8), so it was aborted and everything below is `--short` (ShortRun: 3 warmup, 3 iterations, 1 launch). Errors are wide; treat figures as order-of-magnitude, rerun without `--short` for tighter numbers.
- **In-process toolchain.** BenchmarkDotNet 0.15.8 throws `GetRuntimeVersion not implemented for NotRecognized` for the net11 target, so benchmarks run with `InProcessEmitToolchain` (no per-benchmark child process; slightly less isolation than the default).
- **Open** uses an iteration setup (fresh sealer/opener, 4096 pre-sealed frames, `OperationsPerInvoke=4096`) because the replay window rejects reused sequence numbers. BDN runs it with InvocationCount=1; its error is very large in the short job (median 249 ns).
- The numbers are from one machine on a laptop, not a controlled bench.

## Micro-benchmarks (ShortRun, mean per operation)

| Benchmark | Mean | Allocated | Notes |
|---|---:|---:|---|
| AudioFrame.Serialize (300 B payload) | 16.9 ns | 344 B | |
| AudioFrame.TryParse | 16.8 ns | 328 B | copies payload |
| Handshake.Serialize | 6.2 ns | 48 B | |
| Handshake.TryParse | 4.9 ns | 40 B | |
| FrameSealer.Seal (300 B) | 306 ns | 360 B | AES-256-GCM |
| FrameOpener.TryOpen (300 B) | 323 ns (median 249) | 673 B | very noisy, see above |
| OpusFrameEncoder.Encode (960 samples, 440 Hz sine) | 167.5 us | 117,833 B | 1.7% of one core at 100 frames/s |
| OpusFrameDecoder.Decode | 30.6 us | 27,840 B | 0.3% of one core |
| OpusFrameDecoder.Conceal (no next packet) | 25.8 us | 19,896 B | |
| JitterBuffer Push+Pull (one 10 ms tick) | 44.9 ns | 56 B | |
| RoomId.Derive (cached) | 771 ns | 304 B | PBKDF2 master cached; first call pays 100k iterations |
| MWB DATA package build (`Bytes` getter) | 50.8 ns | 144 B | |
| MWB DATA package parse (`new DATA(bytes)`) | 42.3 ns | 168 B | |
| MWB Encryption stream round-trip, 32 B | 79.0 ms | 2.53 KB | per connection: 2x PBKDF2-SHA512 100k |
| MWB Encryption stream round-trip, 64 B | 87.2 ms | 2.76 KB | per connection |

The MWB encryption round-trip is dominated by PBKDF2 key derivation (one per direction); it is a per-connection cost, not per-packet. Steady-state per-packet AES-CBC cost on an already-open stream was not measured separately (the stream pair needs a duplex transport; skipped, not silently). MWB `Package` itself is only constants; the build/parse code lives in `DATA`, which is what is benchmarked. Both worked without heavy static setup (`Encryption.MyKey` + `InitEncryption()`), so nothing was skipped for static-state reasons.

## Relay (console harness, loopback, 1 KB frames)

Method: the relay runs as its own process on 127.0.0.1 with per-IP, rate and room limits raised through `Relay__*` environment variables (so the limiters are not what is measured). Clients are two `RelayClient` instances in one room in the harness process.

- Cold start: process launch to first successful `GET /healthz`, 5 runs.
- Latency: A sends 1 KB, relay forwards to B, B echoes, relay forwards to A. 200 warm-up then 20,000 samples; one-way is about half the round trip.
- Throughput: A sends flat out for 10 s, B counts frames received.
- RSS: `Process.WorkingSet64` and `PrivateMemorySize64` of the relay process, idle after start and 3 s after 100 room pairs (200 raw WebSockets) connected and idle.

| Metric | Result |
|---|---|
| Cold start to first accept | median 568 ms (min 559, max 604) |
| Idle RSS, 0 rooms | working set 54.6 MiB, private 28.4 MiB |
| RTT latency p50 / p95 / p99 / max | 0.098 / 0.196 / 0.241 / 1.742 ms |
| Throughput (10 s) | 93,158 frames/s sent and delivered (91.0 MiB/s), 100.0% delivered |
| RSS after 100 idle room pairs | working set 83.4 MiB, private 56.6 MiB |

Throughput is bounded by the single sending client (one awaited `SendAsync` at a time), not necessarily by the relay.

## What this does not show

Latency on real laptops, campus WiFi and VB-CABLE is unverified; everything here is loopback on one machine.
