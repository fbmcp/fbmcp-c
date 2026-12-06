// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.RegularExpressions;
using Fbmcp.Api.Core.Segments;
using Npgsql;
using NpgsqlTypes;

namespace Fbmcp.Api.Core.Search;

/// <summary>
/// A numeric value over time, one entry per bucket. Empty buckets have a count of 0 and null values.
/// <c>First</c> and <c>Last</c> are the values of the bucket's earliest and latest row.
/// </summary>
internal sealed record RowSeries(
    DateTimeOffset Start, long BucketSeconds, int Buckets, long Total,
    long[] Counts, double?[] Min, double?[] Max, double?[] Avg, double?[] First, double?[] Last);

/// <summary>
/// A numeric attribute of the rows over time, reduced to a few numbers per bucket (the M4 method: first, last, min
/// and max per pixel column draw the same line as every row would). Whole minutes come from the per-minute numeric
/// rollups (docs/performance/chart-rollups.md); the partial minutes at the edges, narrow buckets, and text or attribute filters
/// decode segments.
/// </summary>
internal sealed partial class RowSeriesService(SegmentQuery segments)
{
    public const int MaxBuckets = 4000;

    [GeneratedRegex(@"^[A-Za-z0-9_.\-]{1,128}$")]
    public static partial Regex AttrName();

    public async Task<RowSeries> ReadAsync(RowFilter f, string attr, int buckets, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(f);
        if (!AttrName().IsMatch(attr)) throw new ArgumentException("Not an attribute name.", nameof(attr));
        DateTimeOffset from = f.From?.ToUniversalTime() ?? throw new ArgumentException("From is required.", nameof(f));
        DateTimeOffset to = f.To?.ToUniversalTime() ?? throw new ArgumentException("To is required.", nameof(f));

        long width = RowHistogramService.WidthFor(to - from, buckets);
        long widthNs = width * 1_000_000_000L;
        long fromNs = from.ToUnixTimeMilliseconds() * 1_000_000L;
        long startNs = SegmentFormat.FloorDiv(fromNs, widthNs) * widthNs;
        long endNs = to.ToUnixTimeMilliseconds() * 1_000_000L;
        int n = (int)Math.Max(1, (endNs - startNs + widthNs - 1) / widthNs);

        var acc = new Acc[n];
        CompiledFilter cf = await segments.CompileAsync(f with { From = from, To = to }, ct);
        if (!cf.Nothing)
        {
            long innerFrom = RowHistogramService.CeilMinute(fromNs), innerTo = SegmentFormat.MinuteOf(endNs) * SegmentFormat.NsPerMinute;
            // A rule row's bookkeeping columns have no rollups (RuleColumns), so their series always decodes.
            bool rolledUp = !(f.Rule.Length > 0 && RuleColumns.MaybeBookkeeping(attr));
            if (rolledUp && !cf.HasRowFilter && width >= 60 && innerFrom < innerTo)
            {
                await RollupsAsync(cf, attr, startNs, widthNs, innerFrom, innerTo, acc, ct);
                if (fromNs < innerFrom) await DecodeAsync(cf.WithTime(fromNs, innerFrom), attr, startNs, widthNs, acc, ct);
                if (innerTo < endNs) await DecodeAsync(cf.WithTime(innerTo, endNs), attr, startNs, widthNs, acc, ct);
            }
            else
            {
                await DecodeAsync(cf, attr, startNs, widthNs, acc, ct);
            }
        }

        var counts = new long[n];
        var min = new double?[n];
        var max = new double?[n];
        var avg = new double?[n];
        var first = new double?[n];
        var last = new double?[n];
        for (int i = 0; i < n; i++)
        {
            if (acc[i] is not { N: > 0 } a) continue;
            (counts[i], min[i], max[i], avg[i], first[i], last[i]) = (a.N, a.Min, a.Max, a.Sum / a.N, a.First, a.Last);
        }
        return new RowSeries(DateTimeOffset.FromUnixTimeMilliseconds(startNs / 1_000_000L), width, n, counts.Sum(),
            counts, min, max, avg, first, last);
    }

    private async Task RollupsAsync(
        CompiledFilter cf, string attr, long startNs, long widthNs, long fromNs, long toNs, Acc[] acc, CancellationToken ct)
    {
        RowFilter f = cf.Filter;
        NpgsqlConnection conn = await segments.ConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand { Connection = conn };
        string P(object v, NpgsqlDbType t)
        {
            cmd.Parameters.Add(new NpgsqlParameter { Value = v, NpgsqlDbType = t });
            return "$" + cmd.Parameters.Count;
        }
        var where = new System.Text.StringBuilder();
        where.Append("r.attr = ").Append(P(attr, NpgsqlDbType.Text))
             .Append(" AND r.minute >= ").Append(P(fromNs / SegmentFormat.NsPerMinute, NpgsqlDbType.Bigint))
             .Append(" AND r.minute < ").Append(P(toNs / SegmentFormat.NsPerMinute, NpgsqlDbType.Bigint));
        where.Append(" AND r.rule = ").Append(P(f.Rule, NpgsqlDbType.Varchar));
        if (f.RunId is not null) where.Append(" AND r.run_id = ").Append(P(f.RunId, NpgsqlDbType.Char));
        if (f.WorkflowIds is { } workflows) where.Append(" AND r.workflow = ANY(").Append(P(workflows, NpgsqlDbType.Array | NpgsqlDbType.Varchar)).Append(')');
        if (cf.SourceKeys is not null) where.Append(" AND r.source_key = ANY(").Append(P(cf.SourceKeys, NpgsqlDbType.Array | NpgsqlDbType.Integer)).Append(')');
        string bucket = $"(r.minute * {SegmentFormat.NsPerMinute} - {P(startNs, NpgsqlDbType.Bigint)}) / {P(widthNs, NpgsqlDbType.Bigint)}";
#pragma warning disable CA2100 // Built from constants and numbered parameters only.
        cmd.CommandText = $"""
            SELECT {bucket} AS b, sum(r.n)::bigint, min(r.vmin), max(r.vmax), sum(r.vsum),
                   (array_agg(r.first_ts ORDER BY r.first_ts, r.first_id))[1], (array_agg(r.first_id ORDER BY r.first_ts, r.first_id))[1],
                   (array_agg(r.vfirst ORDER BY r.first_ts, r.first_id))[1],
                   (array_agg(r.last_ts ORDER BY r.last_ts DESC, r.last_id DESC))[1], (array_agg(r.last_id ORDER BY r.last_ts DESC, r.last_id DESC))[1],
                   (array_agg(r.vlast ORDER BY r.last_ts DESC, r.last_id DESC))[1]
            FROM row_rollup_num_1m r WHERE {where} GROUP BY 1
            """;
#pragma warning restore CA2100
        await using NpgsqlDataReader r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            long b = r.GetInt64(0);
            if (b < 0 || b >= acc.Length) continue;
            Merge(acc, (int)b, new Acc
            {
                N = r.GetInt64(1), Min = r.GetDouble(2), Max = r.GetDouble(3), Sum = r.GetDouble(4),
                FirstTs = r.GetInt64(5), FirstId = r.GetInt64(6), First = r.GetDouble(7),
                LastTs = r.GetInt64(8), LastId = r.GetInt64(9), Last = r.GetDouble(10),
            });
        }
    }

    private Task DecodeAsync(CompiledFilter cf, string attr, long startNs, long widthNs, Acc[] acc, CancellationToken ct) =>
        segments.ScanAsync(cf, null, _ => true, (s, d) =>
        {
            int a = d!.AttrIndex(attr);
            if (a < 0) return true;
            int[] idx = cf.AttrIndex(d);
            var local = new Dictionary<long, Acc>();
            for (int i = 0; i < d.Count; i++)
            {
                if (!d.HasTime(i) || d.AttrTag(a, i) == SegmentFormat.TagNull || !cf.Matches(d, i, idx)) continue;
                if (!SegmentFormat.TryNumber(d.AttrBytes(a, i), out double v)) continue;
                long b = SegmentFormat.FloorDiv(d.Ts(i) - startNs, widthNs);
                if (b < 0 || b >= acc.Length) continue;
                long ts = d.Ts(i), id = s.RowId(i);
                var one = new Acc { N = 1, Min = v, Max = v, Sum = v, FirstTs = ts, FirstId = id, First = v, LastTs = ts, LastId = id, Last = v };
                local[b] = local.TryGetValue(b, out Acc? have) ? Combine(have, one) : one;
            }
            lock (acc)
            {
                foreach ((long b, Acc x) in local) Merge(acc, (int)b, x);
            }
            return true;
        }, ct);

    private static void Merge(Acc[] acc, int b, Acc x) => acc[b] = acc[b] is { } have ? Combine(have, x) : x;

    private static Acc Combine(Acc a, Acc b)
    {
        bool bFirst = b.FirstTs < a.FirstTs || (b.FirstTs == a.FirstTs && b.FirstId < a.FirstId);
        bool bLast = b.LastTs > a.LastTs || (b.LastTs == a.LastTs && b.LastId > a.LastId);
        return new Acc
        {
            N = a.N + b.N, Min = Math.Min(a.Min, b.Min), Max = Math.Max(a.Max, b.Max), Sum = a.Sum + b.Sum,
            FirstTs = bFirst ? b.FirstTs : a.FirstTs, FirstId = bFirst ? b.FirstId : a.FirstId, First = bFirst ? b.First : a.First,
            LastTs = bLast ? b.LastTs : a.LastTs, LastId = bLast ? b.LastId : a.LastId, Last = bLast ? b.Last : a.Last,
        };
    }

    private sealed class Acc
    {
        public long N;
        public double Min, Max, Sum, First, Last;
        public long FirstTs, FirstId, LastTs, LastId;
    }
}
