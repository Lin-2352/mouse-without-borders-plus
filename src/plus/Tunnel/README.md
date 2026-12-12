# mwbplus-tunnel

Carries Mouse Without Borders (MWB) keyboard, mouse and clipboard traffic through the relay
(`src/plus/Relay`). Use it on networks that block laptop-to-laptop traffic, such as campus or hotel
WiFi with client isolation. MWB itself is not changed.

## How it works

Run one tunnel on each PC, both with the same tunnel key:

```
MWB (PC 1) --> 127.0.0.2:15100/15101 --> tunnel 1 ==relay (wss, AES-GCM inside)==> tunnel 2 --> 127.0.0.1:15100/15101 --> MWB (PC 2)
```

- Each tunnel listens on `127.0.0.2`, on MWB's two ports: 15100 and 15101 (the TCP port and TCP port + 1).
  It never listens on a network address.
- MWB on PC 1 connects to "PC 2", which the IP mapping points at `127.0.0.2`.
  The tunnel turns each TCP connection into a stream inside one encrypted relay session.
- The peer tunnel connects to its own MWB on `127.0.0.1` and copies the bytes both ways.
  Both sides can open streams at the same time.
- Windows lets the tunnel's `127.0.0.2` listener coexist with MWB's own `0.0.0.0` listener on the same ports.

## Setup (step by step)

1. **Deploy or pick a relay.** See `src/plus/Relay/README.md`. You need its `wss://host/relay` URL.
2. **Make a dedicated tunnel key** on one PC, and copy it to the other PC over a trusted channel:
   ```
   mwbplus-tunnel --gen-key
   ```
3. **Start the tunnel on both PCs** with that key in an environment variable. `--key` also works, but it
   shows in process lists, and the tunnel warns about that.
   ```
   set MWBPLUS_KEY=<the generated key>
   mwbplus-tunnel --relay wss://your-relay.example/relay
   ```
   Wait for `peer key confirmed; tunnel ready` on both. A status line follows every 10 s.
4. **Map the other PC's name in MWB, on both PCs.** Open MWB settings > **IP Mappings** tab. Add one line
   with the *other* PC's machine name and `127.0.0.2`:
   ```
   LAPTOP-B 127.0.0.2
   ```
   On LAPTOP-B, add `LAPTOP-A 127.0.0.2`. The name is the one shown in MWB's machine matrix.
   Leave **Same subnet only** off: 127.0.0.2 is not on your WiFi subnet.
5. Pair the two PCs in MWB as usual, with the MWB security key.
   MWB still does its own encryption inside the tunnel.

If you changed MWB's TCP port, pass `--ports <port>,<port+1>` to both tunnels.

### Options

| Option | Default | Meaning |
|---|---|---|
| `--relay URL` | required | `wss://` relay URL (`ws://` only with `--allow-insecure-relay`, for local tests) |
| `--key KEY` / `MWBPLUS_KEY` | required | Shared tunnel key, 16+ characters |
| `--ports A,B` | `15100,15101` | Ports to listen on, and to dial on the other side |
| `--listen-address IP` | `127.0.0.2` | Loopback address that MWB is pointed at (loopback only) |
| `--dial-address IP` | `127.0.0.1` | Where the local MWB listens (loopback only) |
| `--max-streams N` | 64 | Concurrent connections. Extra ones are refused and logged. |
| `--gen-key` | | Print a new random key |

## Status and errors

- Relay state changes print as they happen: `Connecting`, `Connected` (no peer yet), `PeerPresent` and `Disconnected`.
- The status line shows `peer=yes/no`, `session=up/verifying/down`, the stream counts and the bytes in each direction.
- **Stuck at `relay=Connected peer=no`**: the other tunnel is not in your relay room. The room comes from the key, so check
  that both PCs use **the same key and the same relay URL**, and that the other tunnel is running. A key mismatch looks
  exactly like this: the two tunnels never meet.
- **`AUTH-FAIL=n`**: appears only if two tunnels in the same room use different keys (for example, a stale tunnel left running).
  No data passes, and local connections are refused.
- **The peer goes away** (closed, network lost, relay restarted): every stream is closed at once, so MWB sees the
  connection drop and reconnects later. The tunnel handshakes again when the peer comes back.
- **`dial 127.0.0.1:15101 failed ... is Mouse Without Borders running?`**: MWB is not listening on the peer.
  The stream is closed on both sides.
- **`dropped inbound frame: ...`**: something invalid arrived (bad frame, unknown stream, window violation).
  It is dropped and counted (`bad-frames=`), and the tunnel keeps running.

## Security notes

- **Use a dedicated random key** (`--gen-key`). Never reuse your MWB security key, and don't share one key with
  `mwbplus-audio`. The tunnel uses a separate relay room even when the keys match, but separate keys
  keep one leaked key from exposing both.
- Each session handshakes fresh random salts. A PBKDF2-stretched key (100k iterations) feeds per-direction
  AES-256-GCM keys, with a replay window. This is the same code as `mwbplus-audio` (`src/plus/Audio` `SessionCrypto`).
  Nothing is sent in the clear except the per-session salts and the relay room id. The room id is derived from the key,
  but stretched so it can't be brute-forced quickly.
- The relay sees only ciphertext, sizes and timing. Treat it as untrusted.
- A peer with the right key can only make this tunnel connect to the listed ports on the loopback dial address.
- Every inbound frame is authenticated before use. Malformed or hostile frames are dropped and counted, never trusted.

## Limits

- **Adds the relay round trip** to every mouse move and key press: on the order of tens of ms, more with a distant relay.
  Input will feel slower than a direct LAN connection.
- Throughput is capped at about 550 KB/s per tunnel. The tunnel paces itself to 400 frames/s to stay under the
  relay's 500 frames/s rate limit, so large clipboard or file transfers are slow.
- Frames of the message port (15101: mouse and keyboard) are sent before clipboard-port (15100) frames, so input
  stays responsive during a clipboard transfer. A frame already being sent is not interrupted, and the clipboard
  still gets one frame after every 8 message-port frames, so continuous input cannot starve it. `--ports` with a different second port
  keeps 15101 as the priority port unless changed in code.
- After 30 s without a peer the status line adds "no peer yet: check that both sides use the same key and relay URL".
- One peer per tunnel (a relay room holds two). For three PCs, run separate tunnel pairs on other loopback addresses.
- **Unverified:** a real MWB-to-MWB session through the tunnel, and real campus WiFi.
  Only loopback tests exist: byte-exact 1 MB both ways, concurrent streams, close propagation, wrong key,
  peer loss, dial refusal, stream limit, and fuzzed frames.

## Build and test

```
dotnet build src/plus/Tunnel -warnaserror
dotnet test src/plus/Tunnel.Tests
```
