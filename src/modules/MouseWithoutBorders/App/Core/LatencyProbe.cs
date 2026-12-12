// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

using MouseWithoutBorders.Class;

namespace MouseWithoutBorders.Core;

// Records how long the input hook callback spends in SkSend plus release pacing (opt-in via the LatencyProbe setting).
// Both hooks record on the input callback thread; a 1 s timer thread flushes idle windows, hence the (uncontended) lock.
internal sealed class LatencyProbe
{
    // The timer starts with the type, which the JIT may initialise before the probe is first switched on;
    // while the probe is off each tick only clears an empty window.
    internal static readonly LatencyProbe Shared = CreateShared();

    private readonly Lock gate = new();
    private readonly long[] ring;
    private readonly long intervalTicks;
    private readonly Action<long[], long, long> report;
    private int count;
    private int next;
    private long total;
    private long max;
    private long windowStart = -1;
    private Timer flushTimer;

    internal LatencyProbe(int capacity, long intervalTicks, Action<long[], long, long> report)
    {
        ring = new long[capacity];
        this.intervalTicks = intervalTicks;
        this.report = report;
    }

    internal void Record(long startTimestamp, long endTimestamp)
    {
        long elapsed = endTimestamp - startTimestamp;
        long[] snapshot = null;
        long snapshotMax = 0;
        long snapshotTotal = 0;

        lock (gate)
        {
            if (windowStart < 0)
            {
                windowStart = endTimestamp;
            }

            ring[next] = elapsed;
            next = (next + 1) % ring.Length;
            count = Math.Min(count + 1, ring.Length);
            total++;
            max = Math.Max(max, elapsed);

            if (endTimestamp - windowStart >= intervalTicks)
            {
                snapshot = TakeWindow(out snapshotMax, out snapshotTotal);
                windowStart = endTimestamp;
            }
        }

        if (snapshot != null)
        {
            report(snapshot, snapshotMax, snapshotTotal);
        }
    }

    // Timer path: report a window that has elapsed even when no further input arrives. While the probe is off the
    // pending samples are dropped, so a re-enabled probe starts clean.
    // shortcut: an off-on toggle faster than one tick keeps the old samples; track a setting generation if that matters.
    internal void Tick(long now, bool enabled)
    {
        long[] snapshot = null;
        long snapshotMax = 0;
        long snapshotTotal = 0;

        lock (gate)
        {
            if (!enabled)
            {
                _ = TakeWindow(out _, out _);
                windowStart = -1;
                return;
            }

            if (total > 0 && now - windowStart >= intervalTicks)
            {
                snapshot = TakeWindow(out snapshotMax, out snapshotTotal);
                windowStart = -1;
            }
        }

        if (snapshot != null)
        {
            report(snapshot, snapshotMax, snapshotTotal);
        }
    }

    private static LatencyProbe CreateShared()
    {
        var probe = new LatencyProbe(
            4096,
            30 * Stopwatch.Frequency,
            (samples, max, total) => Task.Run(() => Logger.Log(Summarize(samples, max, total, Stopwatch.Frequency))));
        probe.flushTimer = new Timer(_ => probe.Tick(Stopwatch.GetTimestamp(), Setting.Values.LatencyProbe), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        return probe;
    }

    private long[] TakeWindow(out long windowMax, out long windowTotal)
    {
        long[] snapshot = new long[count];
        Array.Copy(ring, snapshot, count);
        windowMax = max;
        windowTotal = total;
        count = next = 0;
        total = max = 0;
        return snapshot;
    }

    // Nearest-rank percentiles; the input array is not modified.
    internal static (long P50, long P95, long Max) Percentiles(long[] samples)
    {
        if (samples.Length == 0)
        {
            return (0, 0, 0);
        }

        long[] sorted = (long[])samples.Clone();
        Array.Sort(sorted);
        int n = sorted.Length;
        return (sorted[((50 * n) + 99) / 100 - 1], sorted[((95 * n) + 99) / 100 - 1], sorted[n - 1]);
    }

    internal static string Summarize(long[] samples, long maxTicks, long total, long frequency)
    {
        var (p50, p95, _) = Percentiles(samples);
        long Us(long ticks) => ticks * 1_000_000 / frequency;
        return string.Format(CultureInfo.InvariantCulture, "LatencyProbe SkSend+pacing: n={0} p50={1}us p95={2}us max={3}us", total, Us(p50), Us(p95), Us(maxTicks));
    }
}
