# ADR 0001: Scope of the Rust port

- Status: **Proposed** (owner decides; no code is reverted by this document)
- Date: 2026-12-12
- Branch: `rust-perf`
- Evidence: [RUST_FEASIBILITY.md](../RUST_FEASIBILITY.md), [bench/after.md](../bench/after.md), [bench/baseline.md](../bench/baseline.md)

## Context

MWB++ is C#. A Rust workspace (`src/rust`) holds two pieces: `mwbplus-native` (a cdylib wrapping libopus, selected by `MWBPLUS_OPUS=native` or `OpusBackend.Native`, default stays managed Concentus, never a silent fallback) and `mwbplus-relay` (a protocol-compatible relay server). A rule fixed before measuring decides what is worth porting: >= 1.5x faster including FFI AND >= 50 us per 10 ms frame or >= 1% of a core. For the relay: >= 1.5x lower RSS or cold start, with equal-or-better throughput and latency.

Measured on one laptop with loopback and no audio hardware: P/Invoke floor 3.7 ns; native Opus encode 1.62x faster (full job, 196 to 121 us), decode 1.66x (39 to 24 us), conceal 1.86x; Rust relay cold start 43 ms vs 327 ms, idle RSS 6.8 vs 53.6 MiB, 33 vs 83 MiB under 100 room pairs, latency equal or better, throughput 0.61-0.77x.

## Decision drivers

- Do not port what is already cheap: frames, crypto, jitter and the socket loop cost 5-306 ns per frame against a 50 us bar.
- Keep the default C# behaviour unchanged; the native path stays opt-in.
- Avoid a native-DLL dependency in the default install unless it earns it.
- Honest limits: short-job noise, in-process BDN, one machine, no hardware.

## Options

### A. Port nothing; revert both Rust pieces, keep the numbers
- For: no native dependency, no second toolchain (Rust, CMake/Ninja, MSVC linker) to maintain.
- Against: throws away a measured encode saving (75 us per frame) and a large relay footprint win.

### B. Keep native Opus opt-in; keep the Rust relay as an opt-in alternative (recommended)
- Opus: encode meets both clauses of the rule. Decode and conceal meet the ratio clause only (39 and 37 us, under 50 us, under 1% core), so by the rule alone they do not justify being ported; they ship in the same switch and stay opt-in at no cost to default users.
- Relay: footprint criterion met by 2.5-10x; throughput clause not met (0.61-0.77x) by a strict reading.
- Default behaviour is unchanged, so risk is limited to users who opt in.

### C. Make both the default
- Opus gain is borderline against the older baseline (1.38x vs the 167.5 us managed figure) and unverified on audio hardware.
- Would make a native DLL a hard dependency and turn FFI/libopus faults into process-level risks (a panic is mapped to an error code, but a native crash is not recoverable from C#).
- Throughput deficit in the relay would become the default behaviour.
- Rejected on evidence.

### D. Native Opus encode only; drop native decode/conceal and the Rust relay
- Strictest reading of the rule. Smallest native surface.
- Gives up the cheap decode gain (about 16 us per frame) and the relay footprint win; both are small code, already built and tested.

## Recommendation (the owner decides)

| Piece | Recommendation | Reason |
|---|---|---|
| Native Opus (encode) | **Keep, opt-in only** | Passes the rule at the point estimate only: 1.62x including FFI (error ranges 196.1 +/- 12.5 us vs 121.0 +/- 6.4 us give 1.44x to 1.82x; 1.38x against the older baseline.md figure), 75 us per 10 ms frame, about 0.75% of a core freed. Confirm on a quiet machine before any default flip. |
| Native Opus (decode, conceal) | **Keep, opt-in only** (revert is also defensible, option D) | Fail the cost clause (under 50 us, under 1% core) so they are not justified on speed; they are retained because the switch is per codec instance and removing them saves no maintenance of note. This is a judgement call, not a rule pass. |
| Rust relay | **Keep as opt-in alternative; do not replace the C# relay yet** | Footprint 7.6x cold start, 7.9x idle RSS, 2.5x loaded RSS; latency equal or better; but strict "equal-or-better throughput" fails (0.61-0.77x, cause not profiled). If the owner reads the criterion as latency-or-throughput, it passes. Deploying it is outside this plan. |
| Frames, crypto, jitter, SocketStuff | **Stay C#** | Predicted no gain: baseline ns 5-306 vs FFI 3.7 ns; far below 50 us / 1%. |

## Consequences

- Positive: a measured, documented decision; default install and wire format untouched; low-footprint relay available for small hosts; native encode available for low-CPU laptops.
- Negative: two extra toolchains for contributors who want the Rust pieces (Rust, Ninja, MSVC linker); a second relay implementation to keep protocol-identical (parity tests exist, Task 2); the native DLL must ship next to the exe for opt-in.
- Risks: results are from one laptop, short-job noise, in-process BDN, loopback only. The encode ratio is 1.38x if compared with the baseline.md managed figure instead of the same-process pair. Rust relay throughput deficit is unexplained. None of the audio latency, quality or campus-WiFi behaviour is verified on hardware.
- Follow-up (not done here): rerun encode with a full job on a quiet machine; profile the relay's write path; decide on default flips only after hardware tests.
