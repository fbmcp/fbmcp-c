// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text;
using Fbmcp.Api.Core.Segments;
using Npgsql;
using NpgsqlTypes;

namespace Fbmcp.Api.Core.Search;

/// <summary>A numeric attribute of the rows: how many numeric values it has, and their range.</summary>
internal sealed record RowAttr(string Attr, long Count, double Min, double Max);

/// <summary>
/// The numeric attributes of the rows in a time range, most frequent first: what the portal offers to chart,
/// so nobody has to guess attribute names. Whole minutes come from the per-minute numeric rollups
/// (docs/performance/chart-rollups.md); the partial minutes at the edges decode segments, like the series
/// endpoint. Text and attribute filters are not supported: they would decode every segment.
/// </summary>
internal sealed class RowAttrsService(SegmentQuery segments)
{
    /// <param name="f">The row filters. <c>From</c> and <c>To</c> are required.</param>
    public async Task<IReadOnlyList<RowAttr>> ListAsync(RowFilter f, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(f);
        DateTimeOffset from = f.From?.ToUniversalTime() ?? throw new ArgumentException("From is required.", nameof(f));
        DateTimeOffset to = f.To?.ToUniversalTime() ?? throw new ArgumentException("To is required.", nameof(f));

        long fromNs = from.ToUnixTimeMilliseconds() * 1_000_000L;
        long endNs = to.ToUnixTimeMilliseconds() * 1_000_000L;
        var found = new Dictionary<string, Acc>(StringComparer.Ordinal);

        CompiledFilter cf = await segments.CompileAsync(f with { From = from, To = to }, ct);
        if (!cf.Nothing)
        {
            long innerFrom = RowHistogramService.CeilMinute(fromNs), innerTo = SegmentFormat.MinuteOf(endNs) * SegmentFormat.NsPerMinute;
            if (innerFrom < innerTo)
            {
                await RollupsAsync(cf, innerFrom, innerTo, found, ct);
                if (fromNs < innerFrom) await DecodeAsync(cf.WithTime(fromNs, innerFrom), found, ct);
                if (innerTo < endNs) await DecodeAsync(cf.WithTime(innerTo, endNs), found, ct);
            }
            else
            {
                await DecodeAsync(cf, found, ct);
            }
        }

        return
        [
            .. found.Select(kv => new RowAttr(kv.Key, kv.Value.N, kv.Value.Min, kv.Value.Max))
                .OrderByDescending(a => a.Count).ThenBy(a => a.Attr, StringComparer.Ordinal),
        ];
    }

    private async Task RollupsAsync(CompiledFilter cf, long fromNs, long toNs, Dictionary<string, Acc> found, CancellationToken ct)
    {
        RowFilter f = cf.Filter;
        NpgsqlConnection conn = await segments.ConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand { Connection = conn };
        string P(object v, NpgsqlDbType t)
        {
            cmd.Parameters.Add(new NpgsqlParameter { Value = v, NpgsqlDbType = t });
            return "$" + cmd.Parameters.Count;
        }
        var where = new StringBuilder();
        where.Append("r.minute >= ").Append(P(fromNs / SegmentFormat.NsPerMinute, NpgsqlDbType.Bigint))
             .Append(" AND r.minute < ").Append(P(toNs / SegmentFormat.NsPerMinute, NpgsqlDbType.Bigint));
        where.Append(" AND r.rule = ").Append(P(f.Rule, NpgsqlDbType.Varchar));
        if (f.RunId is not null) where.Append(" AND r.run_id = ").Append(P(f.RunId, NpgsqlDbType.Char));
        if (f.WorkflowIds is { } workflows) where.Append(" AND r.workflow = ANY(").Append(P(workflows, NpgsqlDbType.Array | NpgsqlDbType.Varchar)).Append(')');
        if (cf.SourceKeys is not null) where.Append(" AND r.source_key = ANY(").Append(P(cf.SourceKeys, NpgsqlDbType.Array | NpgsqlDbType.Integer)).Append(')');
#pragma warning disable CA2100 // Built from constants and numbered parameters only.
        cmd.CommandText = $"SELECT r.attr, sum(r.n)::bigint, min(r.vmin), max(r.vmax) FROM row_rollup_num_1m r WHERE {where} GROUP BY r.attr";
#pragma warning restore CA2100
        await using NpgsqlDataReader r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            Merge(found, r.GetString(0), new Acc { N = r.GetInt64(1), Min = r.GetDouble(2), Max = r.GetDouble(3) });
        }
    }

    private Task DecodeAsync(CompiledFilter cf, Dictionary<string, Acc> found, CancellationToken ct) =>
        segments.ScanAsync(cf, null, _ => true, (_, d) =>
        {
            var local = new Dictionary<string, Acc>(StringComparer.Ordinal);
            // As the rollups: a rule row's bookkeeping columns are not numeric attributes (RuleColumns).
            var names = new HashSet<string>(d!.Attrs, StringComparer.Ordinal);
            bool[] skip = [.. d.Attrs.Select(x => cf.Filter.Rule.Length > 0 && RuleColumns.IsBookkeeping(x, names))];
            for (int i = 0; i < d.Count; i++)
            {
                if (!d.HasTime(i) || !cf.InTime(d, i)) continue;
                for (int a = 0; a < d.Attrs.Length; a++)
                {
                    if (skip[a] || d.AttrTag(a, i) == SegmentFormat.TagNull || !SegmentFormat.TryNumber(d.AttrBytes(a, i), d.DecimalComma && d.AttrTag(a, i) != SegmentFormat.TagJson, out double v)) continue;
                    string name = d.Attrs[a];
                    var one = new Acc { N = 1, Min = v, Max = v };
                    local[name] = local.TryGetValue(name, out Acc? have) ? Combine(have, one) : one;
                }
            }
            lock (found)
            {
                foreach ((string name, Acc x) in local) Merge(found, name, x);
            }
            return true;
        }, ct);

    private static void Merge(Dictionary<string, Acc> found, string name, Acc x) =>
        found[name] = found.TryGetValue(name, out Acc? have) ? Combine(have, x) : x;

    private static Acc Combine(Acc a, Acc b) => new() { N = a.N + b.N, Min = Math.Min(a.Min, b.Min), Max = Math.Max(a.Max, b.Max) };

    private sealed class Acc
    {
        public long N;
        public double Min, Max;
    }
}
