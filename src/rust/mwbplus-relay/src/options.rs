//! Configuration with the same names as RelayOptions.cs: env `Relay__Key` or CLI `--Relay:Key=value` (CLI wins, keys case-insensitive).

use std::net::IpAddr;
use std::time::Duration;

#[derive(Debug, Clone, PartialEq)]
pub struct RelayOptions {
    pub max_frame_bytes: usize,
    pub max_rooms: usize,
    pub max_connections_per_ip: usize,
    pub rate_per_second: f64,
    pub burst: f64,
    pub idle_timeout: Duration,
    pub send_timeout: Duration,
    /// Opt-in: key the per-IP cap on the first X-Forwarded-For address, only when the TCP peer is a trusted proxy.
    pub trust_forwarded_for: bool,
    pub trusted_proxies: Vec<IpAddr>,
}

impl Default for RelayOptions {
    fn default() -> Self {
        Self {
            max_frame_bytes: 64 * 1024,
            max_rooms: 1000,
            max_connections_per_ip: 20,
            rate_per_second: 500.0,
            burst: 1000.0,
            idle_timeout: Duration::from_secs(120),
            send_timeout: Duration::from_secs(10),
            trust_forwarded_for: false,
            trusted_proxies: Vec::new(),
        }
    }
}

/// .NET TimeSpan text: `[d.]hh:mm:ss[.fffffff]`, or plain seconds.
pub fn parse_timespan(s: &str) -> Option<Duration> {
    let s = s.trim();
    if let Ok(secs) = s.parse::<u64>() {
        return Some(Duration::from_secs(secs));
    }
    let (days, rest) = match s.split_once('.') {
        Some((d, r)) if r.contains(':') => (d.parse::<u64>().ok()?, r),
        _ => (0, s),
    };
    let mut it = rest.split(':');
    let (h, m, sec) = (it.next()?, it.next()?, it.next()?);
    if it.next().is_some() {
        return None;
    }
    let (h, m) = (h.parse::<u64>().ok()?, m.parse::<u64>().ok()?);
    let sec: f64 = sec.parse().ok()?;
    if h > 23 || m > 59 || !(0.0..60.0).contains(&sec) {
        return None;
    }
    Some(Duration::from_secs(days * 86400 + h * 3600 + m * 60) + Duration::from_secs_f64(sec))
}

impl RelayOptions {
    /// `pairs` are (key, value) with keys like `MaxFrameBytes` (section prefix already stripped); later wins.
    pub fn from_pairs(pairs: &[(String, String)]) -> Result<Self, String> {
        let mut o = Self::default();
        for (k, v) in pairs {
            let bad = |what: &str| format!("Relay:{k} must be {what}, got '{v}'.");
            match k.to_ascii_lowercase().as_str() {
                "maxframebytes" => o.max_frame_bytes = v.parse().map_err(|_| bad("an integer"))?,
                "maxrooms" => o.max_rooms = v.parse().map_err(|_| bad("an integer"))?,
                "maxconnectionsperip" => {
                    o.max_connections_per_ip = v.parse().map_err(|_| bad("an integer"))?
                }
                "ratepersecond" => o.rate_per_second = v.parse().map_err(|_| bad("a number"))?,
                "burst" => o.burst = v.parse().map_err(|_| bad("a number"))?,
                "idletimeout" => {
                    o.idle_timeout = parse_timespan(v).ok_or_else(|| bad("a time span"))?
                }
                "sendtimeout" => {
                    o.send_timeout = parse_timespan(v).ok_or_else(|| bad("a time span"))?
                }
                "trustforwardedfor" => {
                    o.trust_forwarded_for = match v.to_ascii_lowercase().as_str() {
                        "true" => true,
                        "false" => false,
                        _ => return Err(bad("true or false")),
                    }
                }
                "trustedproxies" => {
                    o.trusted_proxies = v
                        .split(',')
                        .map(str::trim)
                        .filter(|s| !s.is_empty())
                        .map(|s| s.parse::<IpAddr>().map(|a| a.to_canonical()))
                        .collect::<Result<_, _>>()
                        .map_err(|_| bad("comma-separated IP addresses"))?
                }
                _ => {}
            }
        }
        o.validate()?;
        Ok(o)
    }

    pub fn validate(&self) -> Result<(), String> {
        if self.max_frame_bytes < 16 {
            return Err("Relay:MaxFrameBytes must be >= 16.".into());
        }
        if self.max_rooms < 1 {
            return Err("Relay:MaxRooms must be >= 1.".into());
        }
        if self.max_connections_per_ip < 1 {
            return Err("Relay:MaxConnectionsPerIp must be >= 1.".into());
        }
        if self.rate_per_second.is_nan()
            || self.rate_per_second <= 0.0
            || self.burst.is_nan()
            || self.burst < 1.0
        {
            return Err("Relay:RatePerSecond must be > 0 and Relay:Burst >= 1.".into());
        }
        if self.idle_timeout.is_zero() || self.send_timeout.is_zero() {
            return Err("Relay:IdleTimeout and Relay:SendTimeout must be positive.".into());
        }
        if self.trust_forwarded_for && self.trusted_proxies.is_empty() {
            return Err("Relay:TrustForwardedFor needs Relay:TrustedProxies.".into());
        }
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::net::IpAddr;

    fn p(k: &str, v: &str) -> (String, String) {
        (k.to_string(), v.to_string())
    }

    #[test]
    fn timespan_forms() {
        assert_eq!(parse_timespan("00:00:01"), Some(Duration::from_secs(1)));
        assert_eq!(parse_timespan("00:02:00"), Some(Duration::from_secs(120)));
        assert_eq!(
            parse_timespan("1.02:03:04"),
            Some(Duration::from_secs(86400 + 7384))
        );
        assert_eq!(
            parse_timespan("00:00:00.5"),
            Some(Duration::from_millis(500))
        );
        assert_eq!(parse_timespan("30"), Some(Duration::from_secs(30)));
        assert_eq!(parse_timespan("abc"), None);
        assert_eq!(parse_timespan("00:61:00"), None);
    }

    #[test]
    fn defaults_match_csharp_and_overrides_apply_case_insensitively() {
        assert_eq!(
            RelayOptions::from_pairs(&[]).unwrap(),
            RelayOptions::default()
        );
        let o = RelayOptions::from_pairs(&[
            p("maxframebytes", "1024"),
            p("IdleTimeout", "00:00:01"),
            p("MaxRooms", "1"),
            p("MaxRooms", "7"),
        ])
        .unwrap();
        assert_eq!(o.max_frame_bytes, 1024);
        assert_eq!(o.idle_timeout, Duration::from_secs(1));
        assert_eq!(o.max_rooms, 7);
    }

    #[test]
    fn invalid_values_are_errors() {
        assert!(RelayOptions::from_pairs(&[p("MaxFrameBytes", "15")]).is_err());
        assert!(RelayOptions::from_pairs(&[p("MaxFrameBytes", "x")]).is_err());
        assert!(RelayOptions::from_pairs(&[p("MaxRooms", "0")]).is_err());
        assert!(RelayOptions::from_pairs(&[p("MaxConnectionsPerIp", "0")]).is_err());
        assert!(RelayOptions::from_pairs(&[p("RatePerSecond", "0")]).is_err());
        assert!(RelayOptions::from_pairs(&[p("Burst", "0.5")]).is_err());
        assert!(RelayOptions::from_pairs(&[p("IdleTimeout", "00:00:00")]).is_err());
        assert!(RelayOptions::from_pairs(&[p("Bogus", "1")]).is_ok()); // unknown keys are ignored like .NET configuration
    }

    #[test]
    fn trust_forwarded_for_is_off_by_default_and_needs_valid_proxies() {
        assert!(!RelayOptions::default().trust_forwarded_for);
        assert!(RelayOptions::from_pairs(&[p("TrustForwardedFor", "true")]).is_err());
        assert!(RelayOptions::from_pairs(&[p("TrustedProxies", "10.0.0.1, nope")]).is_err());
        assert!(RelayOptions::from_pairs(&[p("TrustForwardedFor", "maybe")]).is_err());
        let o = RelayOptions::from_pairs(&[
            p("TrustForwardedFor", "True"),
            p("TrustedProxies", "10.0.0.1, ::ffff:127.0.0.1"),
        ])
        .unwrap();
        assert!(o.trust_forwarded_for);
        assert_eq!(
            o.trusted_proxies,
            vec![
                "10.0.0.1".parse::<IpAddr>().unwrap(),
                "127.0.0.1".parse().unwrap()
            ]
        );
    }
}
