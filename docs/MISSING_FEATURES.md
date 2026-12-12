# Missing features (from the first prompt and README), with acceptance criteria

Listed before any of them was built. Status column updated as work lands on branch `rust-perf`.

| # | Feature | Acceptance criteria | Verification limit | Status |
|---|---|---|---|---|
| 1 | **Keyboard/mouse/clipboard over the relay** (campus WiFi that blocks laptop-to-laptop traffic) | `mwbplus-tunnel` on each laptop bridges MWB's TCP ports (15100 clipboard, 15101 messages) through the relay with end-to-end AES-GCM; MWB needs only a Name-to-IP mapping to 127.0.0.2; no edit to SocketStuff; 1 MB byte-exact both ways in loopback tests; wrong key gives no data path | Real campus WiFi and real MWB-to-MWB session across two laptops are **unverified** | built, loopback-tested; real-network unverified (`src/plus/Tunnel`) |
| 2 | **MWB in-app latency** | Latency probe (setting, off by default) logs local send-path timing/RTT; `LowLatencyInput` setting (off by default) skips the 10 ms `Thread.Sleep` after button-up/key-up on the input-hook thread (Core/Event.cs) and replaces a 16 ms polling wait in `DoSomethingInUIThread` (not on the input path); upstream tests stay green; per-release pacing cost measured in unit tests | Real feel/latency between laptops and receiving-side effects (double-click, drag, key repeat) **unverified**; Rust does not address this (C# code). Correction: the earlier "1 ms polling" claim was wrong: `MMSleep(1)` sleeps 1 *second* and sits on error/teardown paths | built (opt-in; tray toggles); effect unverified |
| 3 | **Audio controls in the app UI** | Tray menu start/stop of `mwbplus-audio`, key via env var, status in tooltip; process-launch logic unit-tested with a fake runner | UI behaviour and real audio devices **unverified** | built: tray items **Audio relay: Start/Stop**, **Low-latency input**, **Latency probe**; launcher logic unit-tested with a fake runner (14 tests) and a real-process test; the Release app starts without crashing; menu clicks and real audio unverified (`docs/HARDWARE_TEST.md` T4, T5) |

Already done on main: relay server/client, audio core, `mwbplus-audio` companion (UDP + relay), standalone MWB build.

## Spike result for feature 1 (read-only checks)
- Windows lets a `127.0.0.2:15101` listener coexist with MWB's `0.0.0.0:15101` listener in either start order (tested with .NET TcpListener).
- MWB's accept path resolves the peer name by reverse DNS but uses the name claimed in the handshake when they differ (SocketStuff ~1416), so a loopback peer is accepted.
- Name-to-IP mapped addresses skip reverse-DNS validation (SocketStuff ~900-930); `CheckForSameSubNet` only applies when `SameSubNetOnly` is on.
- Conclusion: the tunnel approach needs no SocketStuff change.
