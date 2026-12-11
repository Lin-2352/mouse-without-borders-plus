namespace MwbPlus.Relay;

/// <summary>Per-connection token bucket. Not thread-safe; each connection's reader loop owns one.</summary>
public sealed class TokenBucket
{
    readonly double _perMs;
    readonly double _burst;
    readonly Func<long> _nowMs;
    double _tokens;
    long _last;

    public TokenBucket(double ratePerSecond, double burst, Func<long>? nowMs = null)
    {
        _perMs = ratePerSecond / 1000.0;
        _burst = burst;
        _nowMs = nowMs ?? (() => Environment.TickCount64);
        _tokens = burst;
        _last = _nowMs();
    }

    public bool TryTake()
    {
        var now = _nowMs();
        _tokens = Math.Min(_burst, _tokens + (now - _last) * _perMs);
        _last = now;
        if (_tokens < 1) return false;
        _tokens -= 1;
        return true;
    }
}
