// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Linq.Expressions;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.Core.Search;

/// <summary>What a histogram splits its counts by.</summary>
internal enum HistogramSplit
{
    None,
    Terminal,
    Workflow,
    Archive,
    File,
}

internal sealed record HistogramSeries(string? Key, long Total, long[] Counts);

/// <summary>
/// Counts per time bucket. <c>Start</c> is the first bucket's start; bucket <c>i</c> covers
/// [Start + i × BucketSeconds, Start + (i + 1) × BucketSeconds).
/// </summary>
internal sealed record RowHistogram(DateTimeOffset Start, long BucketSeconds, int Buckets, long Total, IReadOnlyList<HistogramSeries> Series);

/// <summary>
/// Matched rows counted per time bucket, for the portal's charts below the day level that summaries cover.
/// The database does the counting, so a range with millions of rows returns only a few hundred numbers.
/// </summary>
internal sealed class RowHistogramService(FbmcpDbContext db)
{
    public const int MaxBuckets = 2000;
    public const int MaxSeries = 20;

    /// <summary>
    /// The bucket widths, in seconds. A fixed ladder keeps bucket edges the same when the portal pans,
    /// so neighboring requests line up (and cache). Every width divides a day or is a whole number of days.
    /// </summary>
    public static readonly long[] Widths =
        [1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600, 7200, 10800, 21600, 43200, 86400, 2 * 86400, 7 * 86400];

    /// <summary>The narrowest width that fits the range in at most <paramref name="buckets"/> buckets.</summary>
    public static long WidthFor(TimeSpan range, int buckets)
    {
        double seconds = range.TotalSeconds;
        foreach (long w in Widths)
        {
            if (seconds / w <= buckets) return w;
        }
        // Wider than the ladder: whole weeks.
        return (long)Math.Ceiling(seconds / buckets / Widths[^1]) * Widths[^1];
    }

    /// <param name="f">The row filters. <c>From</c> and <c>To</c> are required.</param>
    /// <param name="buckets">The most buckets wanted, usually the chart's width in pixels divided by a few.</param>
    /// <param name="split">What to split the counts by.</param>
    /// <param name="maxSeries">Series beyond this many (by total) are added up in one series with a null key.</param>
    public async Task<RowHistogram> CountAsync(RowFilter f, int buckets, HistogramSplit split, int maxSeries, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(f);
        DateTimeOffset from = f.From?.ToUniversalTime() ?? throw new ArgumentException("From is required.", nameof(f));
        DateTimeOffset to = f.To?.ToUniversalTime() ?? throw new ArgumentException("To is required.", nameof(f));

        long width = WidthFor(to - from, buckets);
        long widthNs = width * 1_000_000_000L;
        // Bucket edges are aligned to the Unix epoch, so they are the same for every request.
        long startNs = FloorDiv(from.ToUnixTimeMilliseconds() * 1_000_000L, widthNs) * widthNs;
        long endNs = to.ToUnixTimeMilliseconds() * 1_000_000L;
        int n = (int)Math.Max(1, (endNs - startNs + widthNs - 1) / widthNs);

        IQueryable<ReportRow> q = RowSearchService.Apply(db.ReportRows.AsNoTracking(), f with { From = from, To = to })
            .Where(r => r.EventTs != null);
        var counts = await q
            .GroupBy(KeyOf(split, startNs, widthNs))
            .Select(g => new { g.Key.Bucket, g.Key.Key, Count = g.LongCount() })
            .ToListAsync(ct);

        var series = counts
            .GroupBy(c => c.Key)
            .Select(g =>
            {
                long[] values = new long[n];
                foreach (var c in g)
                {
                    if (c.Bucket >= 0 && c.Bucket < n) values[c.Bucket] += c.Count;
                }
                return new HistogramSeries(split == HistogramSplit.None ? null : g.Key, values.Sum(), values);
            })
            .OrderByDescending(s => s.Total).ThenBy(s => s.Key, StringComparer.Ordinal)
            .ToList();

        if (series.Count > maxSeries)
        {
            long[] other = new long[n];
            foreach (HistogramSeries s in series.Skip(maxSeries - 1))
            {
                for (int i = 0; i < n; i++) other[i] += s.Counts[i];
            }
            series = [.. series.Take(maxSeries - 1), new HistogramSeries(null, other.Sum(), other)];
        }

        return new RowHistogram(DateTimeOffset.FromUnixTimeMilliseconds(startNs / 1_000_000L), width, n,
            series.Sum(s => s.Total), series);
    }

    private sealed record BucketKey(long Bucket, string Key);

    private static Expression<Func<ReportRow, BucketKey>> KeyOf(HistogramSplit split, long startNs, long widthNs) => split switch
    {
        HistogramSplit.Terminal => r => new BucketKey((r.EventTs!.Value - startNs) / widthNs, r.Terminal),
        HistogramSplit.Workflow => r => new BucketKey((r.EventTs!.Value - startNs) / widthNs, r.Workflow),
        HistogramSplit.Archive => r => new BucketKey((r.EventTs!.Value - startNs) / widthNs, r.Archive),
        HistogramSplit.File => r => new BucketKey((r.EventTs!.Value - startNs) / widthNs, r.File),
        _ => r => new BucketKey((r.EventTs!.Value - startNs) / widthNs, ""),
    };

    private static long FloorDiv(long a, long b) => a / b - (a % b != 0 && (a < 0) != (b < 0) ? 1 : 0);
}
