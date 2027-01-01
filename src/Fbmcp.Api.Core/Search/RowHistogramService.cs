// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Api.Core.Segments;
using Npgsql;
using NpgsqlTypes;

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
/// Whole minutes come from the per-minute rollups; only the partial minutes at the edges, buckets
/// narrower than a minute, and text or attribute filters decode segments. A range with millions of rows returns a
/// few hundred numbers without reading the rows.
/// </summary>
internal sealed class RowHistogramService(SegmentQuery segments)
{
    public const int MaxBuckets = 2000;
    public const int MaxSeries = 20;

    /// <summary>Split by workflow, the portal asks for every workflow in one request (the Overview heatmap has one row each).</summary>
    public const int MaxWorkflowSeries = 200;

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
        long fromNs = from.ToUnixTimeMilliseconds() * 1_000_000L;
        // Bucket edges are aligned to the Unix epoch, so they are the same for every request.
        long startNs = SegmentFormat.FloorDiv(fromNs, widthNs) * widthNs;
        long endNs = to.ToUnixTimeMilliseconds() * 1_000_000L;
        int n = (int)Math.Max(1, (endNs - startNs + widthNs - 1) / widthNs);

        CompiledFilter cf = await segments.CompileAsync(f with { From = from, To = to }, ct);
        var counts = new Dictionary<string, long[]>(StringComparer.Ordinal);
        void Add(string key, long bucket, long count)
        {
            if (bucket < 0 || bucket >= n) return;
            lock (counts)
            {
                if (!counts.TryGetValue(key, out long[]? values)) counts[key] = values = new long[n];
                values[bucket] += count;
            }
        }

        if (!cf.Nothing)
        {
            long innerFrom = CeilMinute(fromNs), innerTo = SegmentFormat.MinuteOf(endNs) * SegmentFormat.NsPerMinute;
            if (!cf.HasRowFilter && width >= 60 && innerFrom < innerTo)
            {
                await RollupsAsync(cf, split, startNs, widthNs, innerFrom, innerTo, Add, ct);
                if (fromNs < innerFrom) await DecodeAsync(cf.WithTime(fromNs, innerFrom), split, startNs, widthNs, Add, ct);
                if (innerTo < endNs) await DecodeAsync(cf.WithTime(innerTo, endNs), split, startNs, widthNs, Add, ct);
            }
            else
            {
                await DecodeAsync(cf, split, startNs, widthNs, Add, ct);
            }
        }

        var series = counts
            .Select(c => new HistogramSeries(split == HistogramSplit.None ? null : c.Key, c.Value.Sum(), c.Value))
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

    internal static long CeilMinute(long ns) => -SegmentFormat.FloorDiv(-ns, SegmentFormat.NsPerMinute) * SegmentFormat.NsPerMinute;

    private async Task RollupsAsync(
        CompiledFilter cf, HistogramSplit split, long startNs, long widthNs, long fromNs, long toNs,
        Action<string, long, long> add, CancellationToken ct)
    {
        RowFilter f = cf.Filter;
        string key = split switch
        {
            HistogramSplit.Terminal => "src.terminal",
            HistogramSplit.Archive => "src.archive",
            HistogramSplit.File => "src.file",
            HistogramSplit.Workflow => "r.workflow::text",
            _ => "''",
        };
        NpgsqlConnection conn = await segments.ConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand { Connection = conn };
        string P(object v, NpgsqlDbType t)
        {
            cmd.Parameters.Add(new NpgsqlParameter { Value = v, NpgsqlDbType = t });
            return "$" + cmd.Parameters.Count;
        }
        var where = new System.Text.StringBuilder();
        where.Append("r.minute >= ").Append(P(fromNs / SegmentFormat.NsPerMinute, NpgsqlDbType.Bigint))
             .Append(" AND r.minute < ").Append(P(toNs / SegmentFormat.NsPerMinute, NpgsqlDbType.Bigint));
        where.Append(" AND r.rule = ").Append(P(f.Rule, NpgsqlDbType.Varchar));
        if (f.RunId is not null) where.Append(" AND r.run_id = ").Append(P(f.RunId, NpgsqlDbType.Char));
        if (f.WorkflowIds is { } workflows) where.Append(" AND r.workflow = ANY(").Append(P(workflows, NpgsqlDbType.Array | NpgsqlDbType.Varchar)).Append(')');
        if (cf.SourceKeys is not null) where.Append(" AND r.source_key = ANY(").Append(P(cf.SourceKeys, NpgsqlDbType.Array | NpgsqlDbType.Integer)).Append(')');
        string bucket = $"(r.minute * {SegmentFormat.NsPerMinute} - {P(startNs, NpgsqlDbType.Bigint)}) / {P(widthNs, NpgsqlDbType.Bigint)}";
#pragma warning disable CA2100 // Built from constants and numbered parameters only.
        // nosemgrep: csharp.lang.security.sqli.csharp-sqli.csharp-sqli -- constants and numbered parameters only
        cmd.CommandText = $"""
            SELECT {bucket} AS b, {key} AS k, sum(r.n)::bigint
            FROM row_rollup_1m r {(split is HistogramSplit.Terminal or HistogramSplit.Archive or HistogramSplit.File ? "JOIN sources src ON src.source_key = r.source_key" : "")}
            WHERE {where} GROUP BY 1, 2
            """;
#pragma warning restore CA2100
        await using NpgsqlDataReader r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) add(r.GetString(1), r.GetInt64(0), r.GetInt64(2));
    }

    private async Task DecodeAsync(
        CompiledFilter cf, HistogramSplit split, long startNs, long widthNs, Action<string, long, long> add, CancellationToken ct)
    {
        var keys = new Dictionary<int, string>();
        if (split is HistogramSplit.Terminal or HistogramSplit.Archive or HistogramSplit.File)
        {
            await segments.Catalog.LoadSourcesAsync(await segments.ConnectionAsync(ct), ct);
        }
        await segments.ScanAsync(cf, null, _ => true, (s, d) =>
        {
            SourceKey? src = split is HistogramSplit.Terminal or HistogramSplit.Archive or HistogramSplit.File ? segments.Catalog.Source(s.SourceKey) : null;
            string key = split switch
            {
                HistogramSplit.Terminal => src?.Terminal ?? "",
                HistogramSplit.Archive => src?.Archive ?? "",
                HistogramSplit.File => src?.File ?? "",
                HistogramSplit.Workflow => s.Workflow,
                _ => "",
            };
            int[] idx = cf.AttrIndex(d!);
            var local = new Dictionary<long, long>();
            for (int i = 0; i < d!.Count; i++)
            {
                if (!d.HasTime(i) || !cf.Matches(d, i, idx)) continue;
                long b = SegmentFormat.FloorDiv(d.Ts(i) - startNs, widthNs);
                local[b] = local.GetValueOrDefault(b) + 1;
            }
            foreach ((long b, long c) in local) add(key, b, c);
            return true;
        }, ct);
    }
}
