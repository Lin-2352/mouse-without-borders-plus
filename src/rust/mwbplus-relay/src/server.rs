//! Relay server: two-peer rooms, binary frames passed through untouched, nothing but event names ever logged.

use std::collections::HashMap;
use std::net::{IpAddr, SocketAddr};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use std::time::Duration;

use axum::body::Bytes;
use axum::extract::ws::{CloseFrame, Message, WebSocket, WebSocketUpgrade};
use axum::extract::{ConnectInfo, Query, State};
use axum::http::{HeaderMap, StatusCode};
use axum::response::{IntoResponse, Response};
use axum::routing::get;
use axum::Router;
use futures_util::{Sink, SinkExt};
use tokio::sync::{mpsc, Notify};
use tokio::time::Instant;

use crate::options::RelayOptions;
use crate::room_id;
use crate::token_bucket::TokenBucket;

const CLOSE_NORMAL: u16 = 1000;
const CLOSE_POLICY: u16 = 1008;
const CLOSE_BAD_TYPE: u16 = 1003;
const CLOSE_TOO_BIG: u16 = 1009;
const QUEUE: usize = 64;
/// Server keep-alive Ping every 20 s; the C# relay sends a keep-alive frame at the same interval (KeepAliveInterval).
const KEEP_ALIVE: Duration = Duration::from_secs(20);

enum Out {
    Joined,
    Left,
    Data(Bytes),
}

struct Peer {
    tx: mpsc::Sender<Out>,
    ready: AtomicBool, // only written under the registry lock
    kick: Notify,      // a peer that cannot take a forwarded frame in time is dropped
}

#[derive(Default)]
struct Inner {
    rooms: HashMap<String, [Option<Arc<Peer>>; 2]>,
    per_ip: HashMap<IpAddr, usize>,
}

struct Registry {
    opts: RelayOptions,
    inner: Mutex<Inner>,
}

impl Registry {
    fn lock(&self) -> std::sync::MutexGuard<'_, Inner> {
        self.inner.lock().unwrap_or_else(|e| e.into_inner())
    }

    fn acquire_ip(&self, ip: IpAddr) -> bool {
        let mut g = self.lock();
        let n = g.per_ip.entry(ip).or_insert(0);
        if *n >= self.opts.max_connections_per_ip {
            return false;
        }
        *n += 1;
        true
    }

    fn release_ip(&self, ip: IpAddr) {
        let mut g = self.lock();
        if let Some(n) = g.per_ip.get_mut(&ip) {
            if *n <= 1 {
                g.per_ip.remove(&ip);
            } else {
                *n -= 1;
            }
        }
    }

    /// Err carries the HTTP status to reject with (409 room full, 503 server full).
    fn join(&self, room: &str, peer: &Arc<Peer>) -> Result<(), StatusCode> {
        let mut g = self.lock();
        if !g.rooms.contains_key(room) {
            if g.rooms.len() >= self.opts.max_rooms {
                return Err(StatusCode::SERVICE_UNAVAILABLE);
            }
            g.rooms.insert(room.to_string(), [None, None]);
        }
        let slots = g.rooms.get_mut(room).expect("inserted above");
        match slots.iter_mut().find(|s| s.is_none()) {
            Some(slot) => {
                *slot = Some(peer.clone());
                Ok(())
            }
            None => Err(StatusCode::CONFLICT),
        }
    }

    fn other(&self, room: &str, me: &Arc<Peer>) -> Option<Arc<Peer>> {
        let g = self.lock();
        g.rooms
            .get(room)?
            .iter()
            .flatten()
            .find(|p| !Arc::ptr_eq(p, me) && p.ready.load(Ordering::SeqCst))
            .cloned()
    }

    /// Marks the peer ready; returns the other peer if it is ready too (both are then told).
    fn mark_ready(&self, room: &str, me: &Arc<Peer>) -> Option<Arc<Peer>> {
        let g = self.lock();
        me.ready.store(true, Ordering::SeqCst);
        g.rooms
            .get(room)?
            .iter()
            .flatten()
            .find(|p| !Arc::ptr_eq(p, me) && p.ready.load(Ordering::SeqCst))
            .cloned()
    }

    /// Removes the peer; returns the remaining peer if both were ready (it must be told).
    fn leave(&self, room: &str, me: &Arc<Peer>) -> Option<Arc<Peer>> {
        let mut g = self.lock();
        let slots = g.rooms.get_mut(room)?;
        for s in slots.iter_mut() {
            if s.as_ref().is_some_and(|p| Arc::ptr_eq(p, me)) {
                *s = None;
            }
        }
        let rest = slots.iter().flatten().next().cloned();
        if rest.is_none() {
            g.rooms.remove(room);
        }
        rest.filter(|o| o.ready.load(Ordering::SeqCst) && me.ready.load(Ordering::SeqCst))
    }
}

/// Everything a connection holds; dropping it (normal end, failed upgrade, panic) frees the slot and the IP count.
struct Session {
    reg: Arc<Registry>,
    ip: IpAddr,
    room: String,
    peer: Arc<Peer>,
}

impl Drop for Session {
    fn drop(&mut self) {
        let remaining = self.reg.leave(&self.room, &self.peer);
        self.reg.release_ip(self.ip);
        tracing::info!("Peer left a room");
        if let Some(r) = remaining {
            // A full queue must not lose the notice (the C# relay waits up to the send timeout too); without a runtime, best effort.
            let timeout = self.reg.opts.send_timeout;
            match tokio::runtime::Handle::try_current() {
                Ok(h) => {
                    h.spawn(async move {
                        let _ = r.tx.send_timeout(Out::Left, timeout).await;
                    });
                }
                Err(_) => {
                    let _ = r.tx.try_send(Out::Left);
                }
            }
        }
    }
}

pub fn router(opts: RelayOptions) -> Router {
    let reg = Arc::new(Registry {
        opts,
        inner: Mutex::new(Inner::default()),
    });
    Router::new()
        .route("/healthz", get(|| async { StatusCode::OK }))
        .route("/relay", get(relay))
        .with_state(reg)
}

/// Serve with the peer address available (needed for the per-IP cap).
pub fn into_service(
    app: Router,
) -> axum::extract::connect_info::IntoMakeServiceWithConnectInfo<Router, SocketAddr> {
    app.into_make_service_with_connect_info::<SocketAddr>()
}

async fn relay(
    State(reg): State<Arc<Registry>>,
    ConnectInfo(addr): ConnectInfo<SocketAddr>,
    headers: HeaderMap,
    ws: WebSocketUpgrade,
    Query(q): Query<HashMap<String, String>>,
) -> Response {
    let Some(room) = q.get("room").filter(|r| room_id::is_valid(r)).cloned() else {
        return StatusCode::BAD_REQUEST.into_response();
    };
    let ip = client_ip(&reg.opts, addr.ip(), &headers);
    if !reg.acquire_ip(ip) {
        tracing::info!("Rejected join: per-IP connection cap");
        return StatusCode::TOO_MANY_REQUESTS.into_response();
    }
    let (tx, rx) = mpsc::channel(QUEUE);
    let peer = Arc::new(Peer {
        tx,
        ready: AtomicBool::new(false),
        kick: Notify::new(),
    });
    if let Err(status) = reg.join(&room, &peer) {
        reg.release_ip(ip);
        tracing::info!("Rejected join: {}", status.as_u16());
        return status.into_response();
    }
    let max = reg.opts.max_frame_bytes;
    let session = Session {
        reg,
        ip,
        room,
        peer,
    };
    // One byte of headroom lets the pump see "max + 1" itself and answer with 1009; anything bigger is refused by the codec.
    ws.max_message_size(max + 1)
        .max_frame_size(max + 1)
        .on_upgrade(move |socket| pump(socket, session, rx))
}

/// The per-IP cap key: the TCP peer, or with TrustForwardedFor the first X-Forwarded-For address when the peer is a trusted proxy.
fn client_ip(opts: &RelayOptions, peer: IpAddr, headers: &HeaderMap) -> IpAddr {
    let peer = peer.to_canonical();
    if !opts.trust_forwarded_for || !opts.trusted_proxies.contains(&peer) {
        return peer;
    }
    headers
        .get("x-forwarded-for")
        .and_then(|v| v.to_str().ok())
        .and_then(|v| v.split(',').next()?.trim().parse::<IpAddr>().ok())
        .map_or(peer, |a| a.to_canonical()) // unparseable or missing header: count the proxy itself
}

async fn pump(mut ws: WebSocket, s: Session, mut rx: mpsc::Receiver<Out>) {
    let opt = s.reg.opts.clone();
    tracing::info!("Peer joined a room");
    if let Some(other) = s.reg.mark_ready(&s.room, &s.peer) {
        let _ = s.peer.tx.try_send(Out::Joined);
        let _ = other.tx.try_send(Out::Joined);
    }
    let start = Instant::now();
    let now_ms = || start.elapsed().as_millis() as u64;
    let mut bucket = TokenBucket::new(opt.rate_per_second, opt.burst, now_ms());
    let mut deadline = Instant::now() + opt.idle_timeout;
    let mut keep_alive = tokio::time::interval_at(Instant::now() + KEEP_ALIVE, KEEP_ALIVE);
    loop {
        tokio::select! {
            _ = keep_alive.tick() => {
                if !matches!(tokio::time::timeout(opt.send_timeout, ws.send(Message::Ping(Bytes::new()))).await, Ok(Ok(()))) {
                    tracing::debug!("Keep-alive ping failed");
                    return;
                }
            }
            _ = tokio::time::sleep_until(deadline) => {
                tracing::info!("Closing connection: idle timeout");
                close(&mut ws, CLOSE_POLICY, "idle timeout").await;
                return;
            }
            _ = s.peer.kick.notified() => return,
            out = rx.recv() => {
                let Some(out) = out else { return };
                if !send_batch(&mut ws, out, &mut rx, opt.send_timeout).await {
                    tracing::warn!("Send to peer failed; dropping that peer.");
                    return;
                }
            }
            msg = ws.recv() => {
                let msg = match msg {
                    None => return,
                    Some(Ok(m)) => m,
                    Some(Err(e)) => {
                        if is_too_big(e) {
                            tracing::info!("Closing connection: frame too large");
                            close(&mut ws, CLOSE_TOO_BIG, "frame too large").await;
                        } else {
                            tracing::debug!("Connection ended abruptly");
                        }
                        return;
                    }
                };
                let data = match msg {
                    Message::Close(_) => {
                        close(&mut ws, CLOSE_NORMAL, "bye").await;
                        return;
                    }
                    Message::Ping(_) | Message::Pong(_) => continue, // protocol keep-alive: neither counts as activity nor consumes tokens
                    Message::Text(t) => {
                        deadline = Instant::now() + opt.idle_timeout;
                        if t.len() > opt.max_frame_bytes {
                            close(&mut ws, CLOSE_TOO_BIG, "frame too large").await;
                            return;
                        }
                        if !bucket.try_take(now_ms()) {
                            tracing::info!("Closing connection: rate limit");
                            close(&mut ws, CLOSE_POLICY, "rate limit").await;
                            return;
                        }
                        // The only text a client may send is the keep-alive "ping"; it is consumed, never forwarded.
                        if t.as_str() != "ping" {
                            close(&mut ws, CLOSE_BAD_TYPE, "binary only").await;
                            return;
                        }
                        continue;
                    }
                    Message::Binary(b) => b,
                };
                deadline = Instant::now() + opt.idle_timeout;
                if data.len() > opt.max_frame_bytes {
                    tracing::info!("Closing connection: frame too large");
                    close(&mut ws, CLOSE_TOO_BIG, "frame too large").await;
                    return;
                }
                if !bucket.try_take(now_ms()) {
                    tracing::info!("Closing connection: rate limit");
                    close(&mut ws, CLOSE_POLICY, "rate limit").await;
                    return;
                }
                if let Some(other) = s.reg.other(&s.room, &s.peer) {
                    if other.tx.send_timeout(Out::Data(data), opt.send_timeout).await.is_err() {
                        tracing::warn!("Send to peer failed; dropping that peer.");
                        other.kick.notify_one();
                    }
                }
            }
        }
    }
}

/// Feeds `first` and what is already queued (at most QUEUE more), then flushes once: one socket write per burst
/// instead of one per frame. Like the C# relay, `limit` applies to each frame (and to the flush), not to the whole
/// batch. False when a send fails or times out.
async fn send_batch<S: Sink<Message> + Unpin>(
    ws: &mut S,
    first: Out,
    rx: &mut mpsc::Receiver<Out>,
    limit: Duration,
) -> bool {
    if !within(limit, ws.feed(message(first))).await {
        return false;
    }
    for _ in 0..QUEUE {
        let Ok(next) = rx.try_recv() else { break };
        if !within(limit, ws.feed(message(next))).await {
            return false;
        }
    }
    within(limit, ws.flush()).await
}

async fn within<E>(
    limit: Duration,
    send: impl std::future::Future<Output = Result<(), E>>,
) -> bool {
    matches!(tokio::time::timeout(limit, send).await, Ok(Ok(())))
}

fn message(out: Out) -> Message {
    match out {
        Out::Joined => Message::Text("joined".into()),
        Out::Left => Message::Text("left".into()),
        Out::Data(b) => Message::Binary(b),
    }
}

/// The codec refuses a message over the size limit with a capacity error; anything else is a broken connection.
fn is_too_big(e: axum::Error) -> bool {
    matches!(
        e.into_inner().downcast::<tungstenite::Error>().map(|b| *b),
        Ok(tungstenite::Error::Capacity(
            tungstenite::error::CapacityError::MessageTooLong { .. }
        ))
    )
}

/// Sends Close and waits briefly for the client's reply so it sees the code.
async fn close(ws: &mut WebSocket, code: u16, reason: &'static str) {
    let _ = ws
        .send(Message::Close(Some(CloseFrame {
            code,
            reason: reason.into(),
        })))
        .await;
    let _ = tokio::time::timeout(Duration::from_secs(2), async {
        while let Some(Ok(_)) = ws.recv().await {}
    })
    .await;
}

#[cfg(test)]
mod tests {
    use super::*;

    fn peer() -> (Arc<Peer>, mpsc::Receiver<Out>) {
        let (tx, rx) = mpsc::channel(QUEUE);
        let p = Arc::new(Peer {
            tx,
            ready: AtomicBool::new(false),
            kick: Notify::new(),
        });
        (p, rx)
    }

    #[test]
    fn oversize_is_detected_by_the_capacity_variant_not_by_text() {
        let cap = axum::Error::new(tungstenite::Error::Capacity(
            tungstenite::error::CapacityError::MessageTooLong {
                size: 10,
                max_size: 1,
            },
        ));
        assert!(is_too_big(cap));
        assert!(!is_too_big(axum::Error::new(std::io::Error::other(
            "frame too long"
        ))));
    }

    #[tokio::test(flavor = "current_thread")]
    async fn server_sends_a_keep_alive_ping_every_20_seconds() {
        use futures_util::StreamExt;
        let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
        let addr = listener.local_addr().unwrap();
        tokio::spawn(async move {
            axum::serve(listener, into_service(router(RelayOptions::default())))
                .await
                .unwrap();
        });
        let url = format!("ws://{addr}/relay?room={}", "A".repeat(room_id::LENGTH));
        let (mut ws, _) = tokio_tungstenite::connect_async(url).await.unwrap();
        // Paused only after the real-socket handshake, so auto-advance cannot fire timers mid-handshake.
        tokio::time::pause();
        let t0 = Instant::now();
        let msg = tokio::time::timeout(Duration::from_secs(60), ws.next())
            .await
            .expect("no ping within 60 s")
            .unwrap()
            .unwrap();
        assert!(
            matches!(msg, tokio_tungstenite::tungstenite::Message::Ping(_)),
            "{msg:?}"
        );
        // Only a lower bound: auto-advance may skip past later timers while the real socket is read.
        let e = t0.elapsed();
        assert!(e >= Duration::from_secs(19), "first ping too early: {e:?}");
    }

    /// A sink whose every send takes `each`.
    fn slow_sink(each: Duration) -> impl Sink<Message, Error = std::io::Error> + Unpin {
        Box::pin(futures_util::sink::unfold(
            (),
            move |(), _: Message| async move {
                tokio::time::sleep(each).await;
                Ok(())
            },
        ))
    }

    #[tokio::test(start_paused = true)]
    async fn send_timeout_applies_per_frame_not_per_batch() {
        let (tx, mut rx) = mpsc::channel(QUEUE);
        for _ in 0..2 {
            tx.try_send(Out::Data(Bytes::from_static(b"x"))).unwrap();
        }
        // Three frames of 600 ms each: every one is within the 1 s limit, the batch as a whole is not.
        let mut ws = slow_sink(Duration::from_millis(600));
        let first = Out::Data(Bytes::from_static(b"x"));
        assert!(send_batch(&mut ws, first, &mut rx, Duration::from_secs(1)).await);
        assert!(
            rx.try_recv().is_err(),
            "the whole queue went out in one batch"
        );
    }

    #[tokio::test(start_paused = true)]
    async fn a_frame_slower_than_the_send_timeout_drops_the_peer() {
        let (_tx, mut rx) = mpsc::channel(QUEUE);
        let mut ws = slow_sink(Duration::from_secs(2));
        let first = Out::Data(Bytes::from_static(b"x"));
        assert!(!send_batch(&mut ws, first, &mut rx, Duration::from_secs(1)).await);
    }

    #[tokio::test]
    async fn left_notice_survives_a_full_survivor_queue() {
        let reg = Arc::new(Registry {
            opts: RelayOptions::default(),
            inner: Mutex::new(Inner::default()),
        });
        let ip: IpAddr = "127.0.0.1".parse().unwrap();
        let (a, _rx_a) = peer();
        let (b, mut rx_b) = peer();
        reg.join("room", &a).unwrap();
        reg.join("room", &b).unwrap();
        reg.mark_ready("room", &a);
        reg.mark_ready("room", &b);
        for _ in 0..QUEUE {
            b.tx.try_send(Out::Data(Bytes::from_static(b"x"))).unwrap();
        }
        assert!(b.tx.try_send(Out::Joined).is_err(), "queue must be full");

        drop(Session {
            reg: reg.clone(),
            ip,
            room: "room".into(),
            peer: a,
        });

        let mut data = 0;
        loop {
            match tokio::time::timeout(Duration::from_secs(5), rx_b.recv()).await {
                Ok(Some(Out::Data(_))) => data += 1,
                Ok(Some(Out::Left)) => break,
                other => panic!("no Left notice after {data} frames: {}", other.is_ok()),
            }
        }
        assert_eq!(data, QUEUE);
    }
}
