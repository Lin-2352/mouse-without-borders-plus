# Owner test procedure (needs real hardware)

Everything below was **not** run by the author: it needs two physical Windows laptops. Run it before relying on this fork. Each test lists exact steps and a pass criterion. Record results in the table at the end.

Prepare once, on both laptops:

1. Build the binaries (see the README "Build and test" section), or use a release build of `src/plus/Tunnel`, `src/plus/AudioApp` and `src/modules/MouseWithoutBorders/App`.
2. Start a relay both laptops can reach with outbound HTTPS/WSS (`src/plus/Relay/README.md`, or `src/rust/mwbplus-relay`). Use `wss://`.
3. Generate two separate keys with `mwbplus-tunnel --gen-key` and `mwbplus-audio --gen-key`. Never reuse your Mouse Without Borders security key.

## T1. Tunnel on a home LAN (baseline)

1. On both laptops: `set MWBPLUS_KEY=<tunnel key>` then `mwbplus-tunnel --relay wss://<relay>/relay`. The status line must show `peer=yes` on both within 30 s.
2. In Mouse Without Borders on laptop 1, set Name-to-IP for laptop 2's machine name to `127.0.0.2`. Do the same on laptop 2 for laptop 1.
3. Connect the two MWB machines using MWB's normal security key and move the mouse across the screen edge.

**Pass:** the cursor crosses in both directions, typing works on the remote screen, and a 5 MB file or clipboard image copies across.
**Fail signals:** `peer=no` for more than 30 s shows a hint to check the key and relay URL; if MWB shows the other machine as "disconnected", re-check the Name-to-IP entry.

## T2. Tunnel on campus WiFi (the point of this feature)

1. Put both laptops on the campus network that blocks laptop-to-laptop traffic. First confirm that blocking: `ping <other laptop's IP>` fails.
2. Repeat T1 steps 1-3.

**Pass:** same as T1. Note the added delay by eye (cursor lag) and, with `LatencyProbe` on (T4), the logged numbers.

## T3. Audio both ways (VB-CABLE)

1. Install VB-CABLE on both laptops. Set each laptop's default playback device to the "CABLE Input".
2. On both: `set MWBPLUS_KEY=<audio key>`, run `mwbplus-audio --list-devices` once to see the device names, then start `mwbplus-audio --machine-id pc1 --relay wss://<relay>/relay --capture CABLE --render "<part of your speakers' name>"` (use `pc2` on the other laptop). `--direction both` is the default. See `src/plus/AudioApp/README.md`.
3. Play music on laptop 1. Then on laptop 2. Then both at once.

**Pass:** the sound plays on the *other* laptop's real speakers; the sending laptop's own speakers stay silent; no echo loop when both play; the status line shows underruns well below 1 per minute after 5 minutes. Expect one underrun at the start of any silence longer than about 40 ms (the receiver buffers only 20-40 ms; the sender fills silence only after 150 ms), so a few per minute are normal with gaps in the music.
**Also record:** one-way delay by clapping near a mic or by video, and whether silence (nothing playing) followed by audio starting causes a click or dropout.

## T4. LowLatencyInput and LatencyProbe (opt-in)

Turn them on from the tray menu: right-click the Mouse Without Borders tray icon, then check **Low-latency input** and **Latency probe** (they were settings-file only before). The menu shows items only when MWB runs with its original UI visible, not in service mode.

1. With **Low-latency input** OFF: double-click a folder on the remote screen 20 times; drag a window 20 times; hold a key to check repeat.
2. Turn it ON and repeat exactly.
3. With **Latency probe** ON, read the logged send-path timings in the MWB log (every 30 s while input is active).

**Pass:** with ON, double-click, drag and key repeat behave exactly as with OFF (no missed double-clicks, no stuck buttons, no dropped key-ups). Any difference means turn it back OFF and report it.
**Not claimed:** that it feels faster. Record your honest impression and the probe numbers.

## T5. Tray audio relay

1. Set `MWBPLUS_KEY` as a user environment variable (`setx MWBPLUS_KEY <audio key>`), set the `AudioRelayExePath` and `AudioRelayArgs` settings in MWB's `settings.json` (args: the relay URL and devices; never the key; `--key` is rejected).
2. Right-click the tray icon, choose **Audio relay: Start**, check the tooltip status; choose **Audio relay: Stop**.

**Pass:** it starts one process, shows status, stops it, and nothing is left in Task Manager. Killing MWB while it runs leaves the audio process running (known limit): confirm and end it by hand.

## Results

| Test | Date | Pass/Fail | Notes |
|---|---|---|---|
| T1 |  |  |  |
| T2 |  |  |  |
| T3 |  |  |  |
| T4 |  |  |  |
| T5 |  |  |  |
