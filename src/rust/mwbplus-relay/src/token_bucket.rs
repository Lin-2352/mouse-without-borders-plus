//! Per-connection token bucket (same maths as TokenBucket.cs). The caller supplies the clock.

pub struct TokenBucket {
    per_ms: f64,
    burst: f64,
    tokens: f64,
    last_ms: u64,
}

impl TokenBucket {
    pub fn new(rate_per_second: f64, burst: f64, now_ms: u64) -> Self {
        Self {
            per_ms: rate_per_second / 1000.0,
            burst,
            tokens: burst,
            last_ms: now_ms,
        }
    }

    pub fn try_take(&mut self, now_ms: u64) -> bool {
        self.tokens = self
            .burst
            .min(self.tokens + now_ms.saturating_sub(self.last_ms) as f64 * self.per_ms);
        self.last_ms = now_ms;
        if self.tokens < 1.0 {
            return false;
        }
        self.tokens -= 1.0;
        true
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn burst_then_refuse_then_refill() {
        let mut b = TokenBucket::new(10.0, 3.0, 0);
        assert!(b.try_take(0) && b.try_take(0) && b.try_take(0));
        assert!(!b.try_take(0));
        assert!(!b.try_take(99)); // 0.99 tokens
        assert!(b.try_take(100)); // 1 token
        assert!(!b.try_take(100));
    }

    #[test]
    fn refill_is_capped_at_burst() {
        let mut b = TokenBucket::new(1000.0, 2.0, 0);
        assert!(b.try_take(0));
        assert!(b.try_take(60_000));
        assert!(b.try_take(60_000));
        assert!(!b.try_take(60_000));
    }
}
