// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Diagnostics;
using System.Globalization;
using System.Threading.Tasks;

namespace MouseWithoutBorders.Core;

// Records how long the input hook callback spends in SkSend plus release pacing (opt-in via the LatencyProbe setting).
// Single writer: both low-level hooks run on the input callback thread, so Record takes no lock.
internal sealed class LatencyProbe
{
    internal static readonly LatencyProbe Shared = new(
        4096,
        30 * Stopwatch.Frequency,
        (samples, max, total) => Task.Run(() => Logger.Log(Summarize(samples, max, total, Stopwatch.Frequency))));

    private readonly long[] ring;
    private readonly long intervalTicks;
    private readonly Action<long[], long, long> report;
    private int count;
    private int next;
    private long total;
    private long max;
    private long windowStart = -1;

    internal LatencyProbe(int capacity, long intervalTicks, Action<long[], long, long> report)
    {
        ring = new long[capacity];
        this.intervalTicks = intervalTicks;
        this.report = report;
    }

    internal void Record(long startTimestamp, long endTimestamp)
    {
        long elapsed = endTimestamp - startTimestamp;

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
            long[] snapshot = new long[count];
            Array.Copy(ring, snapshot, count);
            report(snapshot, max, total);
            count = next = 0;
            total = max = 0;
            windowStart = endTimestamp;
        }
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
