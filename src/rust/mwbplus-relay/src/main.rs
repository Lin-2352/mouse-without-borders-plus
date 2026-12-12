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

/// Kestrel's choice: ASPNETCORE_URLS, else ASPNETCORE_HTTP_PORTS (each port on all interfaces), else localhost:5000; empty counts as unset.
fn listen_urls(urls: Option<String>, http_ports: Option<String>) -> String {
    let set = |v: Option<String>| v.filter(|s| !s.trim().is_empty());
    set(urls).unwrap_or_else(|| match set(http_ports) {
        Some(p) => p
            .split(';')
            .map(|p| format!("http://+:{}", p.trim()))
            .collect::<Vec<_>>()
            .join(";"),
        None => "http://127.0.0.1:5000".into(),
    })
}

fn config() -> Result<(RelayOptions, SocketAddr), String> {
    let mut pairs: Vec<(String, String)> = Vec::new();
    for (k, v) in std::env::vars() {
        if k.len() > 7 && k[..7].eq_ignore_ascii_case("Relay__") {
            pairs.push((k[7..].to_string(), v));
        }
    }
    let mut urls = listen_urls(
        std::env::var("ASPNETCORE_URLS").ok(),
        std::env::var("ASPNETCORE_HTTP_PORTS").ok(),
    );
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

#[cfg(test)]
mod tests {
    use super::*;

    fn s(v: &str) -> Option<String> {
        Some(v.to_string())
    }

    #[test]
    fn urls_follow_aspnetcore_precedence() {
        assert_eq!(listen_urls(None, None), "http://127.0.0.1:5000");
        assert_eq!(listen_urls(None, s("8080")), "http://+:8080");
        assert_eq!(
            listen_urls(None, s("8080;8081")),
            "http://+:8080;http://+:8081"
        );
        assert_eq!(
            listen_urls(s("http://127.0.0.1:1"), s("8080")),
            "http://127.0.0.1:1"
        );
        assert_eq!(listen_urls(s(""), s("8080")), "http://+:8080"); // empty counts as unset, as in .NET
        assert_eq!(listen_urls(None, s("")), "http://127.0.0.1:5000");
        assert_eq!(
            parse_url(&listen_urls(None, s("8080"))).unwrap(),
            "0.0.0.0:8080".parse::<SocketAddr>().unwrap()
        );
    }
}
