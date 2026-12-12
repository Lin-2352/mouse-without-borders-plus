# MWB+ Relay

Self-hostable WebSocket relay. It pairs exactly two peers per room and forwards binary frames to the other peer unchanged. It never inspects or logs payloads and has no telemetry.

## Run

```
dotnet run --project src/plus/Relay --urls http://127.0.0.1:8080
```

Endpoint: `/relay?room=<roomId>` (WebSocket). `/healthz` returns 200.

A Rust port with the same protocol and configuration names lives in `src/rust/mwbplus-relay` (`cargo build --release` in `src/rust`; `--urls http://127.0.0.1:8080` and `Relay__*` / `--Relay:*` work the same). `src/plus/Relay.Tests` runs every integration test against both servers (set `MWBPLUS_RELAY_BIN` or build the release binary first; a missing binary fails the Rust-kind tests, it does not skip them).

The server speaks plain `ws://`. Terminate TLS in a reverse proxy (nginx, Caddy, ...) or configure a Kestrel certificate with the standard settings (`Kestrel__Endpoints__Https__Url`, `Kestrel__Certificates__Default__Path`). Clients refuse non-`wss://` URLs unless `allowInsecure` is set. Reverse-proxy access logs record the `?room=` query, so turn them off or strip the query for this path.

## Protocol

- Room id: 43-char base64url (see `RoomId.Derive(sharedKey)`: HKDF-SHA256, info `mwbplus-room-v1`, 32 bytes). Anything else gets HTTP 400.
- Binary frames from a client are forwarded as-is to the other peer. Frames sent while alone in the room are dropped.
- Server to client text frames are control messages: `joined` (both peers are now present) and `left` (the other peer left).
- Client to server text frame `ping` is a keep-alive. It is consumed, not forwarded. Any other text frame closes the connection (1003).
- Rejections before the upgrade: 409 room already has 2 peers, 503 max rooms reached, 400 bad request or room id.
- Close codes: 1009 frame too large, 1008 rate limit or idle timeout, 1003 text other than `ping`.

## Configuration

Section `Relay`, set in appsettings.json, environment variables (`Relay__MaxFrameBytes=...`) or command line (`--Relay:MaxFrameBytes=...`).

| Key | Default | Meaning |
| --- | --- | --- |
| MaxFrameBytes | 65536 | Largest accepted message |
| MaxRooms | 1000 | Concurrent rooms |
| MaxConnectionsPerIp | 20 | Concurrent connections per remote IP (429 beyond; behind a proxy this is the proxy's IP) |
| RatePerSecond | 500 | Token bucket refill per connection (every message counts, including `ping`) |
| Burst | 1000 | Token bucket size |
| IdleTimeout | 00:02:00 | Close a connection that sends nothing for this long |
| SendTimeout | 00:00:10 | A peer that cannot take a forwarded frame in this time is dropped |
| TrustForwardedFor | false | Opt-in. When true, the per-IP cap uses the first `X-Forwarded-For` address, but only for connections whose TCP peer is listed in `TrustedProxies`. Safe only if your proxy overwrites (not appends to) that header |
| TrustedProxies | (empty) | Comma-separated proxy IP addresses allowed to set `X-Forwarded-For`. Required when `TrustForwardedFor` is true; an invalid address stops the server at startup |

Invalid values stop the server at startup.

## Docker

> The Dockerfiles (this one and `src/rust/mwbplus-relay/Dockerfile`) have **not been built**: the author's machine has no container engine. Treat them as unverified until you run `docker build` yourself.

```
cd src/plus/Relay
docker build -t mwbplus-relay .
docker run -p 8080:8080 -e Relay__MaxRooms=200 mwbplus-relay
```

## Client

```csharp
var room = RoomId.Derive(sharedKey);
await using var client = new RelayClient(new Uri("wss://relay.example.com/relay"), room);
client.StateChanged += s => Console.WriteLine(s); // Connecting, Connected, PeerPresent, Disconnected
client.Start();                                    // reconnects with jittered exponential backoff
await client.SendAsync(frame);                     // throws if not connected
await foreach (var f in client.ReceiveAsync(ct)) { /* ... */ }
```

Limits: the relay hides payload contents only if peers encrypt them; it sees room ids, IPs and frame sizes and timing.
