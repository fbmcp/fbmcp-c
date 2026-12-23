// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Api.Core.Segments;
using Fbmcp.Api.Data;

namespace Fbmcp.Api.Core.Search;

/// <summary>Filters shared by every row search (docs/features/row-queries.md).</summary>
internal sealed record RowFilter
{
    public string? RunId { get; init; }
    /// <summary>One workflow id, or several separated by commas (any of them).</summary>
    public string? Workflow { get; init; }

    /// <summary>The ids of <see cref="Workflow"/>; null for no workflow filter.</summary>
    public string[]? WorkflowIds => Workflow?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    public string? Terminal { get; init; }
    public string? Archive { get; init; }
    public string? File { get; init; }
    public DateTimeOffset? From { get; init; }
    public DateTimeOffset? To { get; init; }

    /// <summary>Text the raw line contains (case-insensitive).</summary>
    public string? Text { get; init; }

    /// <summary>A JSON object the row's attrs must contain, for example {"level":"ERROR"}.</summary>
    public string? Attrs { get; init; }

    /// <summary>
    /// Further conditions on @source and the attributes, all of which must hold, with the operators and meaning of
    /// <c>POST /query</c> (docs/features/row-queries.md). Not @time, and not another workflow's fields.
    /// </summary>
    public IReadOnlyList<Query.QueryFilter> Filters { get; init; } = [];

    /// <summary>"" for match rows; a rule's name for its rule rows (docs/features/rules.md). The two never mix.</summary>
    public string Rule { get; init; } = "";

}

/// <summary>
/// Row search over segments (docs/performance/row-search.md): newest rows first, rows without a time before
/// them, like ORDER BY ts DESC NULLS FIRST, id DESC. Segments are read newest first until the page is certain:
/// a row is final once no unread segment can hold a newer one.
/// </summary>
internal sealed class RowSearchService(SegmentQuery segments)
{
    /// <summary>Totals of searches that check every row (text, attributes) stop here, like Elasticsearch's track_total_hits.</summary>
    public const int MaxCountedTotal = 10_000;

    private const int Batch = 32;

    public async Task<(IReadOnlyList<ReportRow> Items, int Total)> SearchAsync(RowFilter f, int page, int pageSize, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(f);
        CompiledFilter cf = await segments.CompileAsync(f, ct);
        if (cf.Nothing) return ([], 0);
        int want = page * pageSize;
        int skip = (page - 1) * pageSize;

        var picked = new List<Hit>();
        foreach (SegRow s in await segments.UntimedAsync(cf, ct))
        {
            SegmentData d = s.Decode();
            int[] idx = cf.AttrIndex(d);
            for (int i = d.Count - 1; i >= 0; i--)
            {
                if (!d.HasTime(i) && cf.Matches(d, i, idx)) picked.Add(new Hit(long.MaxValue, s.RowId(i), s, d, i));
            }
        }

        // Timed rows, newest first. Ties in time order by id, so a row is final only when it is strictly newer than
        // every unread segment's newest row.
        var timed = new List<Hit>();
        (long, long)? after = null;
        while (picked.Count + timed.Count(h => h.Final) < want)
        {
            List<SegRow> batch = await segments.PageAsync(cf, after, Batch, true, ct);
            if (batch.Count == 0)
            {
                break;
            }
            Hit[][] found = new Hit[batch.Count][];
            await Parallel.ForEachAsync(Enumerable.Range(0, batch.Count),
                new ParallelOptions { MaxDegreeOfParallelism = SegmentQuery.QueryParallelism, CancellationToken = ct },
                (k, _) =>
                {
                    SegRow s = batch[k];
                    SegmentData d = s.Decode();
                    int[] idx = cf.AttrIndex(d);
                    var hits = new List<Hit>();
                    for (int i = 0; i < d.Count; i++)
                    {
                        if (d.HasTime(i) && cf.Matches(d, i, idx)) hits.Add(new Hit(d.Ts(i), s.RowId(i), s, d, i));
                    }
                    found[k] = [.. hits];
                    return ValueTask.CompletedTask;
                });
            foreach (Hit[] hits in found) timed.AddRange(hits);
            SegRow last = batch[^1];
            after = (last.TsMax, last.SegId);
            bool more = batch.Count == Batch;
            long boundary = more ? last.TsMax : long.MinValue;
            for (int i = 0; i < timed.Count; i++)
            {
                if (timed[i].Ts > boundary) timed[i] = timed[i] with { Final = true };
            }
            // Keep only what the page can still need.
            if (timed.Count > 4 * want + 4096)
            {
                timed.Sort(Hit.NewestFirst);
                timed.RemoveRange(want, timed.Count - want);
            }
            if (!more)
            {
                break;
            }
        }
        timed.Sort(Hit.NewestFirst);
        picked.AddRange(timed.Where(h => h.Final));

        var items = new List<ReportRow>(pageSize);
        foreach (Hit h in picked.Skip(skip).Take(pageSize))
        {
            items.Add(SegmentQuery.ToRow(h.Segment, h.Data, h.Pos, await segments.SourceAsync(h.Segment.SourceKey, ct)));
        }
        int total = await TotalAsync(cf, ct);
        return (items, Math.Max(total, Math.Min(picked.Count, MaxCountedTotal)));
    }

    /// <summary>
    /// Exact from segment counts when only whole-segment filters apply; segments cut by the time range or needing a
    /// row check are decoded. Row checks count up to <see cref="MaxCountedTotal"/>.
    /// </summary>
    private async Task<int> TotalAsync(CompiledFilter cf, CancellationToken ct)
    {
        long total = 0;
        if (!cf.HasRowFilter)
        {
            total = cf.FromNs is null && cf.ToNs is null
                ? await segments.SumAsync(cf, "row_count", false, ct)
                : await segments.SumAsync(cf, "timed_rows", true, ct);
            if (cf.FromNs is null && cf.ToNs is null) return (int)Math.Min(total, int.MaxValue);
        }
        long counted = 0;
        bool Inside(SegRow s) => (cf.FromNs is not { } a || s.TsMin >= a) && (cf.ToNs is not { } b || s.TsMax < b);
        // Without a row check only the segments the time range cuts are read.
        string? edges = cf.HasRowFilter ? null
            : $"NOT (s.ts_min >= {cf.FromNs ?? long.MinValue} AND s.ts_max < {cf.ToNs ?? long.MaxValue})";
        await segments.ScanAsync(cf, edges,
            s => cf.HasRowFilter ? !(cf.NoRowCheck(s) && Inside(s)) : !Inside(s),
            (s, d) =>
            {
                long n = 0;
                if (d is null)
                {
                    // Whole segment: counted by SQL when there is no row filter.
                    if (cf.HasRowFilter) n = cf.FromNs is null && cf.ToNs is null ? s.Rows : s.Timed;
                }
                else
                {
                    int[] idx = cf.AttrIndex(d);
                    for (int i = 0; i < d.Count; i++)
                    {
                        if (cf.Matches(d, i, idx)) n++;
                    }
                }
                long now = Interlocked.Add(ref counted, n);
                return !cf.HasRowFilter || total + now < MaxCountedTotal;
            }, ct);
        total += counted;
        return (int)(cf.HasRowFilter ? Math.Min(total, MaxCountedTotal) : Math.Min(total, int.MaxValue));
    }

    public async Task<ReportRow?> GetAsync(long id, CancellationToken ct)
    {
        if (id < 0) return null;
        if (await segments.GetAsync(id >> SegmentFormat.IdShift, ct) is not { } s) return null;
        int pos = (int)(id & ((1 << SegmentFormat.IdShift) - 1));
        if (pos >= s.Rows) return null;
        SegmentData d = s.Decode();
        return SegmentQuery.ToRow(s, d, pos, await segments.SourceAsync(s.SourceKey, ct));
    }

    internal static string EscapeLike(string s) => s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    private sealed record Hit(long Ts, long Id, SegRow Segment, SegmentData Data, int Pos, bool Final = false)
    {
        public static readonly Comparison<Hit> NewestFirst = (a, b) => a.Ts != b.Ts ? b.Ts.CompareTo(a.Ts) : b.Id.CompareTo(a.Id);
    }
}
