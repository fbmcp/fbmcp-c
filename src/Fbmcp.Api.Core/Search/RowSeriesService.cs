// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Fbmcp.Api.Core.Segments;
using Npgsql;
using NpgsqlTypes;

namespace Fbmcp.Api.Core.Search;

/// <summary>One named numeric series over the same buckets as its parent <see cref="RowSeries"/>.</summary>
internal sealed record NamedRowSeries(
    string? Key, long Total,
    long[] Counts, double?[] Min, double?[] Max, double?[] Avg, double?[] Sum, double?[] First, double?[] Last);

/// <summary>
/// A numeric value over time, one entry per bucket. Empty buckets have a count of 0 and null values.
/// <c>First</c> and <c>Last</c> are the values of the bucket's earliest and latest row.
/// </summary>
internal sealed record RowSeries(
    DateTimeOffset Start, long BucketSeconds, int Buckets, long Total,
    long[] Counts, double?[] Min, double?[] Max, double?[] Avg, double?[] Sum, double?[] First, double?[] Last,
    IReadOnlyList<NamedRowSeries>? Series = null);

/// <summary>
/// A numeric attribute of the rows over time, reduced to a few numbers per bucket (the M4 method: first, last, min
/// and max per pixel column draw the same line as every row would). Whole minutes come from the per-minute numeric
/// rollups; the partial minutes at the edges, narrow buckets, and text or attribute filters
/// decode segments.
/// </summary>
internal sealed partial class RowSeriesService(SegmentQuery segments)
{
    public const int MaxBuckets = 4000;
    public const int MaxSplitSeries = 12;

    [GeneratedRegex(@"^[A-Za-z0-9_.\-]{1,128}$")]
    public static partial Regex AttrName();

    [GeneratedRegex(@"^(@source|[A-Za-z0-9_.\-]{1,128})$")]
    public static partial Regex ByName();

    public Task<RowSeries> ReadAsync(RowFilter f, string attr, int buckets, CancellationToken ct) =>
        ReadAsync(f, attr, buckets, null, ct);

    public async Task<RowSeries> ReadAsync(RowFilter f, string attr, int buckets, string? by, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(f);
        if (!AttrName().IsMatch(attr)) throw new ArgumentException("Not an attribute name.", nameof(attr));
        if (!string.IsNullOrEmpty(by) && !ByName().IsMatch(by)) throw new ArgumentException("Not a valid split field.", nameof(by));
        DateTimeOffset from = f.From?.ToUniversalTime() ?? throw new ArgumentException("From is required.", nameof(f));
        DateTimeOffset to = f.To?.ToUniversalTime() ?? throw new ArgumentException("To is required.", nameof(f));

        long width = RowHistogramService.WidthFor(to - from, buckets);
        long widthNs = width * 1_000_000_000L;
        long fromNs = from.ToUnixTimeMilliseconds() * 1_000_000L;
        long startNs = SegmentFormat.FloorDiv(fromNs, widthNs) * widthNs;
        long endNs = to.ToUnixTimeMilliseconds() * 1_000_000L;
        int n = (int)Math.Max(1, (endNs - startNs + widthNs - 1) / widthNs);

        var acc = new Acc[n];
        Dictionary<string, Acc[]>? splitAcc = null;
        Acc[]? nullSplitAcc = null;

        CompiledFilter cf = await segments.CompileAsync(f with { From = from, To = to }, ct);
        if (!cf.Nothing)
        {
            if (!string.IsNullOrEmpty(by))
            {
                (splitAcc, nullSplitAcc) = await DecodeSplitAsync(cf, attr, by, startNs, widthNs, n, acc, ct);
            }
            else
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
        }

        (long[] counts, double?[] min, double?[] max, double?[] avg, double?[] sum, double?[] first, double?[] last) = Materialize(acc, n);
        List<NamedRowSeries>? named = null;
        if (splitAcc is not null)
        {
            var candidates = new List<(string? Key, long Total, Acc[] Buckets)>(splitAcc.Count + (nullSplitAcc is not null ? 1 : 0));
            foreach ((string key, Acc[] arr) in splitAcc)
            {
                long tot = TotalCount(arr);
                if (tot > 0) candidates.Add((key, tot, arr));
            }
            if (nullSplitAcc is not null)
            {
                long tot = TotalCount(nullSplitAcc);
                if (tot > 0) candidates.Add((null, tot, nullSplitAcc));
            }
            named = [.. candidates
                .OrderByDescending(c => c.Total)
                .ThenBy(c => c.Key ?? "", StringComparer.Ordinal)
                .Take(MaxSplitSeries)
                .Select(c =>
                {
                    (long[] sc, double?[] smin, double?[] smax, double?[] savg, double?[] ssum, double?[] sfirst, double?[] slast) = Materialize(c.Buckets, n);
                    return new NamedRowSeries(c.Key, c.Total, sc, smin, smax, savg, ssum, sfirst, slast);
                })];
        }
        return new RowSeries(DateTimeOffset.FromUnixTimeMilliseconds(startNs / 1_000_000L), width, n, counts.Sum(),
            counts, min, max, avg, sum, first, last, named);
    }

    private static long TotalCount(Acc[] acc)
    {
        long sum = 0;
        foreach (Acc? a in acc) if (a is not null) sum += a.N;
        return sum;
    }

    private static (long[] Counts, double?[] Min, double?[] Max, double?[] Avg, double?[] Sum, double?[] First, double?[] Last) Materialize(Acc[] acc, int n)
    {
        var counts = new long[n];
        var min = new double?[n];
        var max = new double?[n];
        var avg = new double?[n];
        var sum = new double?[n];
        var first = new double?[n];
        var last = new double?[n];
        for (int i = 0; i < n; i++)
        {
            if (acc[i] is not { N: > 0 } a) continue;
            (counts[i], min[i], max[i], avg[i], sum[i], first[i], last[i]) = (a.N, a.Min, a.Max, a.Sum / a.N, a.Sum, a.First, a.Last);
        }
        return (counts, min, max, avg, sum, first, last);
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
        // nosemgrep: csharp.lang.security.sqli.csharp-sqli.csharp-sqli -- constants and numbered parameters only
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
                N = r.GetInt64(1),
                Min = r.GetDouble(2),
                Max = r.GetDouble(3),
                Sum = r.GetDouble(4),
                FirstTs = r.GetInt64(5),
                FirstId = r.GetInt64(6),
                First = r.GetDouble(7),
                LastTs = r.GetInt64(8),
                LastId = r.GetInt64(9),
                Last = r.GetDouble(10),
            });
        }
    }

    private Task DecodeAsync(CompiledFilter cf, string attr, long startNs, long widthNs, Acc[] acc, CancellationToken ct)
    {
        HashSet<string> extraFilterAttrs = FilterAttrKeys(cf.Filter.Attrs);
        return segments.ScanProjectedAsync(cf, null, s => Array.IndexOf(s.Attrs, attr) >= 0,
            s => ProjectedAttrIndices(s.Attrs, attr, null, extraFilterAttrs),
            needTime: true, needMeta: false, needRaw: cf.HasText, decodeTextForNumeric: false,
            (s, d) =>
            {
                if (d is null) return true;
                int a = d.AttrIndex(attr);
                if (a < 0) return true;
                int[] idx = cf.AttrIndex(d);
                var local = new Dictionary<long, Acc>();
                for (int i = 0; i < d.Count; i++)
                {
                    if (!d.HasTime(i) || d.AttrTag(a, i) == SegmentFormat.TagNull || !cf.Matches(d, i, idx)) continue;
                    if (!d.TryGetDouble(a, i, out double v)) continue;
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
    }

    private async Task<(Dictionary<string, Acc[]> Splits, Acc[]? NullSplit)> DecodeSplitAsync(
        CompiledFilter cf, string attr, string by, long startNs, long widthNs, int n, Acc[] overall, CancellationToken ct)
    {
        HashSet<string> extraFilterAttrs = FilterAttrKeys(cf.Filter.Attrs);
        bool bySource = by == "@source";
        string? extraAttr = bySource ? null : by;
        var splits = new Dictionary<string, Acc[]>(StringComparer.Ordinal);
        Acc[]? nullSplit = null;

        await segments.ScanProjectedAsync(cf, null, s => Array.IndexOf(s.Attrs, attr) >= 0,
            s => ProjectedAttrIndices(s.Attrs, attr, extraAttr, extraFilterAttrs),
            needTime: true, needMeta: false, needRaw: cf.HasText, decodeTextForNumeric: false,
            (s, d) =>
            {
                if (d is null) return true;
                int a = d.AttrIndex(attr);
                if (a < 0) return true;
                int bIdx = extraAttr is null ? -1 : d.AttrIndex(extraAttr);
                string? sourceKey = bySource ? segments.Catalog.Source(s.SourceKey)?.Terminal : null;
                int[] idx = cf.AttrIndex(d);

                var localOverall = new Dictionary<long, Acc>();
                var localSplit = new Dictionary<string, Dictionary<long, Acc>>(StringComparer.Ordinal);
                Dictionary<long, Acc>? localNull = null;

                for (int i = 0; i < d.Count; i++)
                {
                    if (!d.HasTime(i) || d.AttrTag(a, i) == SegmentFormat.TagNull || !cf.Matches(d, i, idx)) continue;
                    if (!d.TryGetDouble(a, i, out double v)) continue;
                    long b = SegmentFormat.FloorDiv(d.Ts(i) - startNs, widthNs);
                    if (b < 0 || b >= n) continue;

                    long ts = d.Ts(i), id = s.RowId(i);
                    var one = new Acc { N = 1, Min = v, Max = v, Sum = v, FirstTs = ts, FirstId = id, First = v, LastTs = ts, LastId = id, Last = v };
                    localOverall[b] = localOverall.TryGetValue(b, out Acc? have) ? Combine(have, one) : one;

                    string? key;
                    if (bySource)
                    {
                        key = string.IsNullOrEmpty(sourceKey) ? null : sourceKey;
                    }
                    else if (bIdx < 0 || d.AttrTag(bIdx, i) == SegmentFormat.TagNull)
                    {
                        key = null;
                    }
                    else
                    {
                        key = Encoding.UTF8.GetString(d.AttrBytes(bIdx, i));
                        if (key.Length == 0) key = null;
                    }

                    if (key is null)
                    {
                        localNull ??= [];
                        localNull[b] = localNull.TryGetValue(b, out Acc? nh) ? Combine(nh, one) : one;
                    }
                    else
                    {
                        if (!localSplit.TryGetValue(key, out Dictionary<long, Acc>? map))
                            localSplit[key] = map = [];
                        map[b] = map.TryGetValue(b, out Acc? kh) ? Combine(kh, one) : one;
                    }
                }

                lock (overall)
                {
                    foreach ((long b, Acc x) in localOverall) Merge(overall, (int)b, x);
                    foreach ((string k, Dictionary<long, Acc> map) in localSplit)
                    {
                        if (!splits.TryGetValue(k, out Acc[]? target)) splits[k] = target = new Acc[n];
                        foreach ((long b, Acc x) in map) Merge(target, (int)b, x);
                    }
                    if (localNull is not null)
                    {
                        nullSplit ??= new Acc[n];
                        foreach ((long b, Acc x) in localNull) Merge(nullSplit, (int)b, x);
                    }
                }
                return true;
            }, ct);

        return (splits, nullSplit);
    }

    private static HashSet<string> FilterAttrKeys(string? attrsJson)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrEmpty(attrsJson) && JsonNode.Parse(attrsJson) is JsonObject o)
        {
            foreach ((string k, _) in o) keys.Add(k);
        }
        return keys;
    }

    private static int[] ProjectedAttrIndices(string[] attrs, string mainAttr, string? extraAttr, HashSet<string> filterAttrs)
    {
        var indices = new List<int>(2 + filterAttrs.Count);
        for (int i = 0; i < attrs.Length; i++)
        {
            string name = attrs[i];
            if (name == mainAttr || (extraAttr is not null && name == extraAttr) || filterAttrs.Contains(name))
            {
                indices.Add(i);
            }
        }
        return [.. indices];
    }

    private static void Merge(Acc[] acc, int b, Acc x) => acc[b] = acc[b] is { } have ? Combine(have, x) : x;

    private static Acc Combine(Acc a, Acc b)
    {
        bool bFirst = b.FirstTs < a.FirstTs || (b.FirstTs == a.FirstTs && b.FirstId < a.FirstId);
        bool bLast = b.LastTs > a.LastTs || (b.LastTs == a.LastTs && b.LastId > a.LastId);
        return new Acc
        {
            N = a.N + b.N,
            Min = Math.Min(a.Min, b.Min),
            Max = Math.Max(a.Max, b.Max),
            Sum = a.Sum + b.Sum,
            FirstTs = bFirst ? b.FirstTs : a.FirstTs,
            FirstId = bFirst ? b.FirstId : a.FirstId,
            First = bFirst ? b.First : a.First,
            LastTs = bLast ? b.LastTs : a.LastTs,
            LastId = bLast ? b.LastId : a.LastId,
            Last = bLast ? b.Last : a.Last,
        };
    }

    private sealed class Acc
    {
        public long N;
        public double Min, Max, Sum, First, Last;
        public long FirstTs, FirstId, LastTs, LastId;
    }
}
