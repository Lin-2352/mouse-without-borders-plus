# Mouse Without Borders++

Unofficial fork of **Mouse Without Borders** (from [Microsoft PowerToys](https://github.com/microsoft/PowerToys), MIT). Windows only. Not affiliated with Microsoft. Credits: [NOTICE](NOTICE). License: MIT ([LICENSE](LICENSE)).

Upstream snapshot: PowerToys `13ce65c1e76bf32f82c92095f1dbbade47567526`.

## What exists today

| Piece | Where | State |
|---|---|---|
| Standalone build of Mouse Without Borders (no PowerToys repo needed) | `src/modules/MouseWithoutBorders`, `src/shim/PowerToysShim` | Builds, 283 upstream unit tests pass. GPO policies are treated as "not configured"; telemetry removed; settings in `%APPDATA%\MouseWithoutBordersPlus`. |
| Relay server + client (for client-isolated / campus WiFi) | `src/plus/Relay` | Done and tested on loopback. Not yet used by the keyboard/mouse channel. |
| Audio relay core (Opus, AES-GCM, jitter buffer, WASAPI) | `src/plus/Audio`, `src/plus/Audio.Windows` | Done, unit-tested; real-device behaviour unverified. |
| `mwbplus-audio` companion app (bidirectional audio, direct UDP or relay) | `src/plus/AudioApp` | Done, loopback-tested. See its README. Needs a virtual audio cable such as [VB-CABLE](https://vb-audio.com/Cable/) (not bundled). |

## Not done yet

- Latency improvements inside the Mouse Without Borders app (plan: measure first, then remove 1 ms polling loops and coalesce mouse moves).
- Sending keyboard/mouse/clipboard over the relay (campus WiFi currently only works for audio, via `mwbplus-audio --relay`). Workaround for input: a mesh VPN such as Tailscale.
- Audio settings inside the app UI.
- Hosting the relay: you deploy it yourself (`src/plus/Relay/README.md`).
- No latency, campus-WiFi or real-device audio measurements exist yet; they need two physical laptops.

## Build and test

```
dotnet build src/modules/MouseWithoutBorders/App/MouseWithoutBorders.csproj -c Release
dotnet test src/modules/MouseWithoutBorders/MouseWithoutBorders.UnitTests
dotnet test src/plus/Relay.Tests
dotnet test src/plus/Audio.Tests
dotnet test src/plus/AudioApp.Tests
```
Requires the .NET SDK (developed on 11.0.100-rc.2; app targets net11.0-windows, `src/plus` targets net10.0).

## Security notes

Use a separate random key for audio (`mwbplus-audio --gen-key`); never reuse your Mouse Without Borders security key. The relay only forwards ciphertext, but treat it as untrusted.
