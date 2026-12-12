# mwbplus-audio

Console tool that streams one PC's audio output to another PC, encrypted, over a direct UDP link or through the relay. It captures a Windows render endpoint with WASAPI loopback (normally a virtual cable), Opus-encodes it, seals it with AES-256-GCM and plays what the peer sends on a local output.

Windows only. Needs the .NET 10 runtime plus the ASP.NET Core runtime (the relay client lives in the Relay project), or publish self-contained.

## One-time setup (each PC)

1. Install a virtual audio cable. VB-CABLE is not bundled; the user installs it from <https://vb-audio.com/Cable/> (donationware, reboot after install).
2. Windows Sound settings: set the default output to **CABLE Input**. Everything you play now goes into the cable instead of the speakers.
3. `mwbplus-audio --list-devices` prints the render endpoints so you can pick names for `--capture` / `--render`.

## Options

```
mwbplus-audio [--key <16+ chars> | env MWBPLUS_KEY] [--machine-id <name>] (--listen <port> | --peer <host:port> | --relay <wss://host/relay>)
              [--capture <substring>] [--render <substring>] [--direction both|send|receive]
              [--allow-insecure-relay] | --list-devices | --gen-key
```

- `--capture` is the render endpoint to loop back (default: first device whose name contains CABLE or Voicemeeter, otherwise an error).
- `--render` is where the remote stream is played (default: the default output). A name that matches several devices is an error that lists them.
- The tool refuses to start if capture and render are the same endpoint (echo guard).
- Exit codes: 0 normal stop, 1 runtime failure (no device, handshake timeout, echo guard), 2 bad arguments.
- The shared key is also the secret that derives the relay room. Treat it like a password. `--gen-key` prints a random 24-character key and exits. Prefer the `MWBPLUS_KEY` environment variable over `--key` (command-line keys show in process lists; a warning is printed). Never reuse your Mouse Without Borders security key here. `--machine-id` is an optional label shown at start-up (default: the machine name); the key directions are derived from the handshake roles.

## Examples

Generate a key once with `mwbplus-audio --gen-key` and set it on both PCs (`set MWBPLUS_KEY=<your-generated-key>`); the examples below read it from the environment.

LAN, direct. UDP only; open the port in the firewall on the listening PC.

```
PC1> mwbplus-audio --machine-id pc1 --listen 5000 --direction send
PC2> mwbplus-audio --machine-id pc2 --peer 192.168.1.10:5000 --direction receive --render "Speakers"
```

Through the relay (see `src/plus/Relay/README.md`; both sides connect out, no port forwarding):

```
PC1> mwbplus-audio --machine-id pc1 --relay wss://relay.example.com/relay --direction send
PC2> mwbplus-audio --machine-id pc2 --relay wss://relay.example.com/relay --direction receive
```

`ws://` relays are refused unless you add `--allow-insecure-relay` (local testing only). A status line prints every 2 s:

```
[Direct] peer=yes sent=200 recv=198 jitter=20ms underruns=0 loss=1.0%
```

`AUTH-FAIL=n` means packets arrived but did not decrypt: the keys differ. If a capture or render device disappears the tool says so and retries every 2 s.

## Bidirectional audio, honestly

The loopback source taps whatever **plays into** a render endpoint. For two-way audio each laptop must:

- capture its own virtual cable (the cable is the default output, so its apps feed the stream), and
- render the **remote** stream to its real speakers or headphones with `--render`.

Never render the remote stream into the cable you capture: the audio would loop back to the sender (the echo guard stops the identical-device case, but not a loop through two different cables or Voicemeeter routing). Use `--direction send` / `receive` for one-way, or two instances with two cables when one PC needs to send and receive on different device pairs: instance 1 captures cable A and sends, instance 2 renders to the speakers; each instance needs its own `--listen` port or relay room (different key). One instance with `--direction both` is fine when capture = cable and render = real speakers.

## Known limits

- Application audio only. There is no microphone capture; to send a mic, route it into the cable yourself.
- Latency is not measured. The jitter buffer targets 20-40 ms plus Opus framing, WASAPI buffers and the network; expect noticeably more than that, and measure it on your own network.
- Loopback delivers nothing while the cable is silent; after 150 ms without captured audio the sender fills the gap with silent frames every 10 ms (ordinary Opus frames). The threshold sits above loopback's own delivery period (about 5 frames every 50 ms), so it never injects silence into playing audio, but the receiver holds less than that, so every silence underruns and re-primes once at its start (and a gap under 150 ms is never filled).
- No clock-drift correction: sender and receiver sound-card clocks differ slightly, so on long sessions the jitter buffer slowly drifts and eventually drops or conceals a frame.
- The echo guard only protects within one session; it cannot see a loop through a second session, another cable or Voicemeeter routing.
- Direct mode: IPv4 listen only, no NAT traversal. The listener locks onto the source of the first valid handshake; later datagrams from other addresses are dropped. A spoofed first handshake can block a session (denial of service) but cannot inject audio, which is authenticated.
- The handshake exchanges salts but does not itself prove the key; a wrong key shows up as `AUTH-FAIL`. If one side restarts, restart the other too (a warning is printed).
- Tested with fake devices over loopback and an in-process relay; not tested against real VB-CABLE hardware paths in this change.
