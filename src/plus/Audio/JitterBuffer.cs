namespace MwbPlus.Audio;

public interface IClock { double NowMs { get; } }

public sealed class SystemClock : IClock
{
    // Stopwatch has sub-ms resolution; TickCount64 steps ~15.6 ms on Windows and would read as fake jitter.
    public double NowMs => System.Diagnostics.Stopwatch.GetTimestamp() * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
}

public enum PullKind
{
    /// <summary>Next frame in order is available.</summary>
    Packet,
    /// <summary>Frame missing while later ones are buffered: caller runs PLC (or FEC from NextPayload).</summary>
    Lost,
    /// <summary>Nothing to play (priming or underrun).</summary>
    Empty,
}

public readonly record struct PullResult(PullKind Kind, byte[]? Payload = null, byte[]? NextPayload = null);

/// <summary>Reorders frames and releases one per 10 ms Pull(). Adaptive prime delay of 20-40 ms from measured jitter.</summary>
public sealed class JitterBuffer
{
    public const double MinTargetMs = 20, MaxTargetMs = 40;
    const double ExtraDepthMs = 40; // buffered beyond target + this => overrun
    readonly IClock _clock;
    readonly SortedDictionary<ulong, byte[]> _buf = [];
    readonly object _lock = new();
    ulong _next;
    bool _hasPlayed, _playing;
    double _startAt;
    double _jitter;            // RFC 3550 style smoothed |transit delta|, ms
    double _lastArrival, _lastSeqMs;
    bool _haveLast;

    public JitterBuffer(IClock clock) => _clock = clock;

    public int Underruns { get; private set; }
    public int Overruns { get; private set; }
    public int LateDrops { get; private set; }
    public int DuplicateDrops { get; private set; }
    public int Lost { get; private set; }
    public double TargetMs { get { lock (_lock) return Target(); } }
    public int Depth { get { lock (_lock) return _buf.Count; } }

    double Target() => Math.Clamp(MinTargetMs + 2 * _jitter, MinTargetMs, MaxTargetMs);

    public void Push(ulong seq, byte[] payload)
    {
        lock (_lock)
        {
            double now = _clock.NowMs;
            if (_hasPlayed && seq < _next) { LateDrops++; return; }
            if (_buf.ContainsKey(seq)) { DuplicateDrops++; return; }

            double seqMs = seq * (double)AudioFormat.FrameMs;
            if (_haveLast)
            {
                double d = Math.Abs((now - _lastArrival) - (seqMs - _lastSeqMs));
                _jitter += (d - _jitter) / 16;
            }
            (_lastArrival, _lastSeqMs, _haveLast) = (now, seqMs, true);

            if (_buf.Count == 0 && !_playing) _startAt = now + Target();
            _buf[seq] = payload;

            while (_buf.Count * (double)AudioFormat.FrameMs > Target() + ExtraDepthMs)
            {
                var oldest = _buf.Keys.First();
                _buf.Remove(oldest);
                Overruns++;
                _hasPlayed = true;
                _next = oldest + 1; // anything older is now late
            }
        }
    }

    public PullResult Pull()
    {
        lock (_lock)
        {
            if (!_playing)
            {
                if (_buf.Count == 0 || _clock.NowMs < _startAt) return new(PullKind.Empty);
                _playing = true;
                _next = Math.Max(_hasPlayed ? _next : 0, _buf.Keys.First());
            }
            if (_buf.Count == 0)
            {
                Underruns++;
                _playing = false; // re-prime on next arrival
                _haveLast = false; // a silence gap is not jitter; do not let it pin the estimate at the cap
                return new(PullKind.Empty);
            }
            ulong seq = _next++;
            _hasPlayed = true;
            if (_buf.Remove(seq, out var p)) return new(PullKind.Packet, p);
            Lost++;
            _buf.TryGetValue(seq + 1, out var following);
            return new(PullKind.Lost, null, following);
        }
    }
}
