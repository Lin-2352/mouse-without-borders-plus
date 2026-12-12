# Rust feasibility report

Date 2026-12-12, branch `rust-perf`. Numbers: [bench/baseline.md](bench/baseline.md) (C# before) and [bench/after.md](bench/after.md) (Rust and FFI). Decision record: [adr/0001-rust-port-scope.md](adr/0001-rust-port-scope.md).

## The rule (fixed before measuring, plan Global Constraints)

Port a candidate only if it is **>= 1.5x faster including FFI AND** the op costs **>= 50 us per 10 ms frame or >= 1% of one core**. Anything else stays C#.
For the relay (a whole process, not a hot loop) the criterion used is: **>= 1.5x lower RSS or cold start, with equal-or-better throughput and latency.**

Measured FFI floor: `mwb_noop` = **3.7 ns** per call (LibraryImport, no arguments). Real calls add span pinning and a copy, which is inside the native Opus numbers below.

## Table

| Candidate | Baseline (C#) | Rust | FFI cost | Ported? | Why |
|---|---|---|---|---|---|
| 1. Frames / handshake / MWB DATA (serialize, parse) | AudioFrame serialize 16.9 ns, parse 16.8 ns; Handshake 6.2 / 4.9 ns; DATA build 50.8 ns, parse 42.3 ns | not benchmarked in Rust | no-op 3.7 ns; array marshalling would add more | **No.** Predicted no gain | Baseline ns = 5-51 vs FFI no-op = 3.7: a port saves at most the op itself and pays 3.7 ns plus pinning on top, so it cannot reach 1.5x. Also 51 ns x 100/s = 0.0005% of a core, 1000x below the 50 us / 1% bar. Fails both clauses. |
| 2. Crypto: AES-GCM (FrameSealer/Opener), MWB AES-CBC stream, PBKDF2 | Seal 306 ns, Open 323 ns (noisy; median 249); MWB stream round-trip 79-87 ms, all of it 2x PBKDF2-SHA512 100k per connection; steady-state CBC per packet not measured | not benchmarked in Rust | no-op 3.7 ns | **No.** Predicted no gain | Baseline ns = 306 vs FFI no-op = 3.7: FFI is not the obstacle, the algorithm is. .NET already calls the OS crypto provider (AES-NI, hardware SHA) so Rust would run the same hardware instructions, no 1.5x available. 306 ns x 100/s = 0.003% core, below 50 us and 1%. PBKDF2 is a once-per-connection cost (not per frame) and the plan forbids touching crypto algorithms. |
| 3. Jitter buffer / playout | Push+Pull 44.9 ns per 10 ms tick | not benchmarked in Rust | no-op 3.7 ns | **No.** Predicted no gain | Baseline ns = 44.9 vs FFI no-op = 3.7. 44.9 ns per 10 ms is 0.0004% of a core, 1000x under the bar; the buffer holds managed byte[] frames that would need copying across FFI. Playout accuracy is a timer/WASAPI matter, not compute. |
| 4. SocketStuff loop (MWB network loop) | not measurable as a micro-benchmark here (WinForms/socket-coupled). Correction: an earlier draft blamed `MMSleep(1)` polling, but `MMSleep(1)` sleeps one *second* and only runs on error/teardown paths; the measured hot-path stalls are a 10 ms `Thread.Sleep` after button/key release (Core/Event.cs) and compute is negligible | not benchmarked in Rust | no-op 3.7 ns vs about 10-16 ms sleep per release | **No.** Out of scope and predicted no gain | The stall is an explicit `Thread.Sleep(10)` (measured 15.3-15.9 ms because of the default 15.6 ms Windows timer tick) vs FFI no-op = 3.7 ns. Compute is negligible; the delay is a sleep, which Rust cannot change. It is upstream MWB code on Windows sockets (plan: do not rewrite SocketStuff). Task 7 handles the wait in C#. Unmeasured: its CPU share. |
| 5. Opus (encode / decode / conceal) | full job: Encode 196.1 us, Decode 39.3 us, Conceal 37.3 us per 10 ms frame (short baseline.md: 167.5 / 30.6 / 25.8 us) | Native encode 121.0 us, decode 23.7 us, conceal 20.1 us | 3.7 ns (0.003% of an encode); included in the Rust figures | **Encode: yes (kept, opt-in). Decode and conceal: no by the rule.** | Encode: 1.62x full job (1.68x and 1.91x short A/B) AND 196 us >= 50 us (1.96% of a core): both clauses met. Decode: 1.66x but 39 us < 50 us and 0.39% < 1%: clause 2 fails. Conceal: 1.86x but 37 us and 0.37%: clause 2 fails. Allocation also falls 117,777 B to 115 B per encode. Caveat: against the older baseline.md managed figure (167.5 us) the encode ratio is 1.38x, below 1.5x; the same-process pair is the fair comparison, but this is borderline. |
| 6. Relay (C# ASP.NET vs Rust axum) | cold start 327 ms (fast-poll; 568 ms baseline.md method); idle RSS 54.6 MiB; 83.4 MiB after 100 room pairs; RTT p50 0.098-0.123 ms, p95 0.196-0.312 ms; 88-93k frames/s | cold start 43 ms; idle RSS 6.8 MiB; 33.2 MiB after 100 pairs; RTT p50 0.080-0.095 ms, p95 0.248-0.252 ms; 57-68k frames/s | not applicable (separate process, no FFI) | **Footprint criterion met, throughput clause NOT met: built, not adopted by the strict rule; owner decides.** | Cold start 7.6x lower, idle RSS 7.9x lower, loaded RSS 2.5x lower: the >= 1.5x footprint clause is met by a wide margin. Latency is equal or better (p50 1.3x lower, p95 within run-to-run spread of C#). Throughput is 0.61-0.77x of C# (single-client-bound harness, so it is a lower bound on the relay's capacity but still lower). Strictly, "equal-or-better throughput" fails. Practical context: the real load is about 100 frames/s per room, 3 orders of magnitude under 57k frames/s. |

## Verdict summary

- Only one hot-path op passes the rule, and only at the point estimate: **Opus encode** (1.62x same-process; plausible range 1.44x-1.82x from the error bars; 1.38x vs the older baseline figure; 75 us per frame saved, about 0.75% of a core). Needs a quiet-machine rerun before any default change.
- Everything else (frames, crypto, jitter, SocketStuff, Opus decode and conceal) is either too cheap to matter (5 ns to 306 ns per frame against a 50 us bar) or bound by something other than compute; they stay C#.
- The Rust relay is a clear footprint win with a throughput deficit that does not matter at audio rates; whether that satisfies "equal-or-better throughput" is the owner's call (see ADR).

## Caveats (honest)

- **Short-job noise.** Same job as baseline (ShortRun) by request: encode CIs exceed the mean. A full default job on the Opus class (about 9 min) was added and is the basis of the table; ratios across runs: encode 1.62 / 1.68 / 1.91, decode 1.66 / 1.42 / 1.57. Decode in run A (1.42x) sits under 1.5x, so decode's ratio clause also flips with noise; its cost clause fails regardless.
- **Managed baseline drift.** Managed encode measured 167.5 us (baseline.md), 207.9, 248.7 and 196.1 us (this session). The 1.5x rule is satisfied by same-process pairs but not by the baseline.md figure (1.38x).
- **In-process BenchmarkDotNet** (net11 not recognised by 0.15.8), so no per-benchmark process isolation.
- **One machine, one laptop, no controlled load.** Re-running the unchanged C# relay moved p50 from 0.098 ms to 0.123 ms.
- **No hardware.** Loopback only; no WASAPI, VB-CABLE, real network or campus WiFi. End-to-end audio latency and any audible quality difference between Concentus and libopus are unverified (SNR parity tests only).
- **Cold start method.** The baseline poller was quantised to 500 ms by Windows connect retries; the fast-poll rows are the comparable ones. Both are in after.md.
- **Not benchmarked in Rust** (rows 1-4): "predicted no gain" is an argument from the measured C# cost and the measured FFI floor, not a Rust measurement. Row 4 and the CPU share of SocketStuff are unmeasured.
- **Rust relay throughput** was not profiled; the cause of 0.6-0.8x is unknown.

## Verification (run on branch rust-perf, 2026-12-12, one Windows 11 laptop, .NET SDK 11.0.100-rc.2, rustc 1.99.1)
| Gate | Result |
|---|---|
| `cargo fmt --check`, `cargo clippy --all-targets -- -D warnings` (CMAKE_GENERATOR=Ninja, from src/rust) | clean |
| `cargo test` | 3 + 8 passed |
| `cargo build --release` | ok (mwbplus_native.dll, mwbplus-relay.exe) |
| `dotnet build -c Release -warnaserror` (App, UnitTests, Audio/Relay/AudioApp/Tunnel tests, bench) | 0 warnings, 0 errors |
| `dotnet test` MWB UnitTests | 300 passed, 1 skipped (283 upstream + 17 new) |
| `dotnet test` Audio / Relay (both server kinds) / AudioApp / Tunnel | 54 / 43 / 42 / 39 passed |
| Audio.Tests with `MWBPLUS_OPUS=native` | 54 passed |
| `dotnet format --verify-no-changes` on src/plus/*, bench | clean. Upstream app: not reformatted (no .editorconfig vendored) |

Unverified: anything on real hardware (two laptops, campus WiFi, VB-CABLE audio, real MWB sessions, feel of `LowLatencyInput`); quiet-machine benchmark rerun; Rust relay write-path throughput.
