# After benchmarks (Rust native Opus + Rust relay vs C#)

Measured 2026-12-12 on branch `rust-perf`, same machine and runtime as [baseline.md](baseline.md) (i9-13980HX laptop, Windows 11, .NET 11.0.0-rc.2, BenchmarkDotNet 0.15.8, in-process emit toolchain). Native library: `src/rust/target/release/mwbplus_native.dll` (release, libopus built from source). Rust relay: `src/rust/target/release/mwbplus-relay.exe` (release).

## Commands

```
cd src/rust && CMAKE_GENERATOR=Ninja cargo build --release
dotnet build bench/MwbPlus.Benchmarks -c Release -warnaserror
dotnet run -c Release --project bench/MwbPlus.Benchmarks --no-build -- --short --filter "*OpusBackendBenchmarks*"   # twice (run A, run B), same job as baseline
dotnet run -c Release --project bench/MwbPlus.Benchmarks --no-build -- --filter "*OpusBackendBenchmarks*"           # full default job, ~9 min (extra, tighter errors)
dotnet run -c Release --project bench/MwbPlus.Benchmarks --no-build -- relay [--rust] [--fast-poll]
```

Job settings: **ShortRun (`--short`), exactly as the baseline.** Managed and Native benchmarks live in one class (`OpusBackendBenchmarks`) and run back-to-back in one process, so they see the same CPU state. Because short-job errors are larger than the means themselves, the same class was also run once with the full default job; the full-job column is the one to trust.

## Opus: managed (Concentus) vs native (Rust cdylib, libopus), 960 stereo samples, 440 Hz sine

Native numbers are measured end to end through `OpusFrameEncoder/Decoder` with `OpusBackend.Native`, so they already **include** the P/Invoke, span pinning and result copy. Ratio = managed / native (higher is better for native).

| Op | Baseline (managed, baseline.md short) | Managed, run A short | Native, run A short | Ratio A | Managed, run B short | Native, run B short | Ratio B | Managed, full job | Native, full job | **Ratio full (incl. FFI)** | Alloc managed / native (full) |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Encode | 167.5 us | 207.9 us | 124.1 us | 1.68x | 248.7 us | 130.4 us | 1.91x | 196.1 us | 121.0 us | **1.62x** | 117,777 B / 115 B |
| Decode | 30.6 us | 32.2 us | 22.7 us | 1.42x | 40.2 us | 25.6 us | 1.57x | 39.3 us | 23.7 us | **1.66x** | 27,840 B / 1,944 B |
| Conceal | 25.8 us | 46.7 us | 23.8 us | 1.96x | 46.3 us | 22.5 us | 2.06x | 37.3 us | 20.1 us | **1.86x** | 19,896 B / 1,944 B |

Short-job error bars (99.9% CI) are 3-5x the mean for the encode rows (for example 207.9 us +/- 978.8 us), so the short ratios only show direction. Run-to-run spread of the managed rows (167 to 249 us encode) is larger than the gap that decides the rule, which is why the full job was added. Full-job CIs: encode managed +/- 12.5 us, native +/- 6.4 us.

### FFI cost

| Item | Value (short A / short B / full) |
|---|---|
| `mwb_noop` (LibraryImport call, no args, returns int) | 3.67 ns / 3.69 ns / 3.68 ns |
| as share of one native encode (121 us) | 0.003% |
| as share of one native decode (23.7 us) | 0.016% |

`mwb_noop` is a floor: real calls also pin the PCM span and copy the packet out, which is in the end-to-end native rows above, not in the 3.7 ns.

### Derived per-frame cost and core share (full job, 100 frames/s per direction)

| Op | Managed | Native | Saving per 10 ms frame | Managed core share | Native core share |
|---|---:|---:|---:|---:|---:|
| Encode | 196.1 us | 121.0 us | 75.1 us | 1.96% | 1.21% |
| Decode | 39.3 us | 23.7 us | 15.6 us | 0.39% | 0.24% |
| Conceal | 37.3 us | 20.1 us | 17.2 us | 0.37% | 0.20% |

## Relay: Rust vs C# (loopback, 1 KB frames, relay in its own process)

Same harness as baseline (`relay`, adds `--rust` to start `mwbplus-relay.exe` instead of `dotnet MwbPlus.Relay.dll`; same `Relay__*` env limits; same 200 warm-up + 20,000 RTT samples, 10 s throughput, 100 room pairs). Columns: baseline.md figures, a C# re-run today (so both relays ran in the same session), and Rust.

Cold start needed a harness fix. The baseline poller let `HttpClient` handle a refused loopback connect, and Windows retries a refused connect after about 500 ms, so cold start was quantised in 500 ms steps (the Rust relay was ready in 49 ms but the poll saw it at 511 ms). `--fast-poll` caps each connect attempt at 15 ms. Both methods are shown; use the fast-poll rows for the comparison.

| Metric | C# baseline.md | C# today (default poll) | Rust (default poll) | C# today (--fast-poll) | Rust (--fast-poll) | Ratio (fast-poll, C# / Rust) |
|---|---:|---:|---:|---:|---:|---:|
| Cold start, median (min-max) | 568 ms (559-604) | 580 ms (570-603) | 511 ms (49-512) | 327 ms (238-338) | 43 ms (40-49) | **7.6x lower** |
| Idle RSS, working set | 54.6 MiB | 54.6 MiB | 6.8 MiB | 53.6 MiB | 6.8 MiB | **7.9x lower** |
| Idle RSS, private | 28.4 MiB | 28.6 MiB | 2.6 MiB | 28.6 MiB | 2.7 MiB | 10.6x lower |
| RSS after 100 room pairs, working set | 83.4 MiB | 83.1 MiB | 33.2 MiB | 82.7 MiB | 33.2 MiB | **2.5x lower** |
| RSS after 100 room pairs, private | 56.6 MiB | 57.7 MiB | 28.9 MiB | 57.5 MiB | 28.9 MiB | 2.0x lower |
| RTT p50 | 0.098 ms | 0.117 ms | 0.080 ms | 0.123 ms | 0.095 ms | 1.3x lower |
| RTT p95 | 0.196 ms | 0.288 ms | 0.248 ms | 0.312 ms | 0.252 ms | 1.2x lower (baseline.md C# p95 0.196 is better than Rust) |
| RTT p99 | 0.241 ms | 0.550 ms | 0.541 ms | 0.759 ms | 0.531 ms | about equal |
| Throughput (frames/s sent = delivered) | 93,158 | 92,644 | 56,711 | 87,825 | 67,564 | **0.77x (Rust lower); 0.61x in the worst pair** |
| Delivered / sent | 100.0% | 100.0% | 100.0% | 100.0% | 100.0% | same |

Throughput is bounded by one awaited `SendAsync` at a time in the C# harness client plus the C# receiver, not by either relay's capacity, but the Rust relay still measured lower in both runs. It was not investigated further (no profiling of the Rust server's write path was done).

## Rerun 2026-12-13

A one-session full-job rerun and a three-run interleaved relay comparison after write batching are recorded in [docs/RUST_FEASIBILITY.md](../RUST_FEASIBILITY.md) (section "Rerun in one session"). Encode 164.8 us vs 99.1 us (1.66x); relay 55.4k vs 69.5k frames/s (Rust 1.26x, final relay code). The throughput row in the table above is the pre-batching measurement.

## Caveats

- Short job: the baseline settings were kept on request, but the CIs are wider than the means for several rows; the full job was added for Opus only. The relay harness is a single-shot console harness (no CIs), run twice for each relay.
- BenchmarkDotNet runs in-process here (the net11 target is not recognised by 0.15.8), so no per-benchmark process isolation.
- One laptop, one OS session, background load not controlled; the C# baseline.md figures and today's C# re-run differ by up to 20% on RTT (0.098 vs 0.123 ms p50) with no code change.
- Loopback only. No real network, no real audio hardware, no WASAPI/VB-CABLE, no campus WiFi: none of this shows end-to-end audio latency. Unverified.
- Native opus uses the libopus built from source by the Rust crate; managed is Concentus 2.2.3 (confirmed managed type at start-up). Bit-exact output is not claimed (parity is by SNR in `NativeOpusParityTests`).
