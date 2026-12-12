use mwbplus_relay::options::RelayOptions;
use mwbplus_relay::server;
use std::net::SocketAddr;

/// shortcut: only the first of several ';'-separated URLs is bound, and only http (TLS belongs in a reverse proxy, as in the C# README).
fn parse_url(urls: &str) -> Result<SocketAddr, String> {
    let first = urls.split(';').next().unwrap_or("").trim();
    let hostport = first
        .strip_prefix("http://")
        .ok_or_else(|| format!("unsupported --urls '{urls}' (http:// only)"))?;
    let hostport = hostport.trim_end_matches('/');
    let hostport = if let Some(p) = hostport
        .strip_prefix("+:")
        .or_else(|| hostport.strip_prefix("*:"))
    {
        format!("0.0.0.0:{p}")
    } else {
        hostport.replace("localhost", "127.0.0.1")
    };
    hostport.parse().map_err(|_| format!("bad --urls '{urls}'"))
}

fn config() -> Result<(RelayOptions, SocketAddr), String> {
    let mut pairs: Vec<(String, String)> = Vec::new();
    for (k, v) in std::env::vars() {
        if k.len() > 7 && k[..7].eq_ignore_ascii_case("Relay__") {
            pairs.push((k[7..].to_string(), v));
        }
    }
    let mut urls =
        std::env::var("ASPNETCORE_URLS").unwrap_or_else(|_| "http://127.0.0.1:5000".into());
    let mut args = std::env::args().skip(1);
    while let Some(a) = args.next() {
        if a == "--urls" {
            urls = args.next().ok_or("--urls needs a value")?;
        } else if let Some(v) = a.strip_prefix("--urls=") {
            urls = v.to_string();
        } else if a.len() > 8 && a[..8].eq_ignore_ascii_case("--Relay:") {
            let (k, v) = a[8..]
                .split_once('=')
                .ok_or_else(|| format!("expected --Relay:Key=value, got '{a}'"))?;
            pairs.push((k.to_string(), v.to_string()));
        } else {
            return Err(format!("unknown argument '{a}'"));
        }
    }
    Ok((RelayOptions::from_pairs(&pairs)?, parse_url(&urls)?))
}

#[tokio::main]
async fn main() {
    tracing_subscriber::fmt()
        .with_max_level(tracing::Level::INFO)
        .with_target(false)
        .with_ansi(false)
        .with_writer(std::io::stderr)
        .init();
    let (opts, addr) = match config() {
        Ok(c) => c,
        Err(e) => {
            eprintln!("{e}");
            std::process::exit(2);
        }
    };
    let listener = match tokio::net::TcpListener::bind(addr).await {
        Ok(l) => l,
        Err(e) => {
            eprintln!("cannot bind {addr}: {e}");
            std::process::exit(1);
        }
    };
    tracing::info!(
        "Listening on {}",
        listener
            .local_addr()
            .map(|a| a.to_string())
            .unwrap_or_default()
    );
    tokio::select! {
        r = axum::serve(listener, server::into_service(server::router(opts))) => {
            if let Err(e) = r { eprintln!("server error: {e}"); std::process::exit(1); }
        }
        _ = tokio::signal::ctrl_c() => {}
    }
}
