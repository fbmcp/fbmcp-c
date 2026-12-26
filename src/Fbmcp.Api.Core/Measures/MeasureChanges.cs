// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Api.Core.Configs;
using Fbmcp.Api.Core.Dedupe;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Fbmcp.Api.Core.Measures;

/// <summary>One read of a dedupe workflow: its run, when it was deduped, and the rows stored after it.</summary>
internal sealed record ExportSide(string RunId, DateTimeOffset At, long Rows);

/// <summary>
/// One dimension value's measure before and after the last read. Measure "" is the row count (the means are null).
/// Before or after is null when the value had no rows then. <see cref="Score"/> is the relative change that ranks it.
/// </summary>
internal sealed record MeasureChange(
    string Dimension, string Value, string Measure, long? BeforeN, double? BeforeMean, long? AfterN, double? AfterMean, double Score);

internal sealed record MeasureChangeList(ExportSide? Previous, ExportSide? Current, IReadOnlyList<MeasureChange> Items);

/// <summary>
/// What the last read of a dedupe workflow changed (docs/features/measures.md). After: the totals of every row stored
/// now. Before: the same without the rows the last read added, with the versions it replaced (<c>row_history</c>)
/// back. Personal fields are left out.
/// </summary>
internal sealed class MeasureChanges(FbmcpDbContext db, Datasets datasets, TimeProvider time)
{
    public async Task<MeasureChangeList> ListAsync(string workflow, long minRows, int limit, CancellationToken ct)
    {
        List<ExportSide> reads = await db.Runs.AsNoTracking()
            .Where(r => r.WorkflowId == workflow && r.Dedupe == DedupeStates.Done)
            .OrderByDescending(r => r.RunId)
            .Take(2)
            .Select(r => new ExportSide(r.RunId, r.DedupeAt ?? r.CreatedAt, r.RowCount))
            .ToListAsync(ct);
        if (reads.Count == 0) return new MeasureChangeList(null, null, []);
        string last = reads[0].RunId;

        Dictionary<(string, string, string), (long N, double Sum)> others = await TotalsAsync(workflow, last, exclude: true, ct);
        Dictionary<(string, string, string), (long N, double Sum)> added = await TotalsAsync(workflow, last, exclude: false, ct);
        long rowsNow = Rows(others) + Rows(added);
        var current = new ExportSide(last, reads[0].At, rowsNow);
        if (reads.Count < 2) return new MeasureChangeList(null, current, []);

        // The versions the last read replaced, added up as fbmcp-c adds up stored rows.
        string? config = await db.Workflows.AsNoTracking().Where(w => w.Id == workflow)
            .Join(db.WorkflowRevisions.AsNoTracking(), w => new { w.Id, Rev = w.LatestRevision }, r => new { Id = r.WorkflowId, Rev = r.Revision }, (w, r) => r.Config)
            .FirstOrDefaultAsync(ct);
        var replaced = new Dictionary<(string, string, string), (long N, double Sum)>();
        if (config is not null)
        {
            await db.Database.OpenConnectionAsync(ct);
            var conn = (NpgsqlConnection)db.Database.GetDbConnection();
            var builder = new TotalsBuilder(DedupeSpec.Of(config), time.GetUtcNow());
            foreach (StoredSegment s in await HistorySegments.ReplacedByAsync(conn, workflow, last, ct)) builder.Add(s);
            foreach (RunMeasure m in builder.TakeMeasures(workflow, "", timed: null)) Add(replaced, m.Dimension, m.Value, m.Measure, m.N, m.Sum);
        }
        var before = new Dictionary<(string, string, string), (long N, double Sum)>(others);
        foreach ((var k, var v) in replaced) Add(before, k.Item1, k.Item2, k.Item3, v.N, v.Sum);
        var after = new Dictionary<(string, string, string), (long N, double Sum)>(others);
        foreach ((var k, var v) in added) Add(after, k.Item1, k.Item2, k.Item3, v.N, v.Sum);
        var previous = new ExportSide(reads[1].RunId, reads[1].At, Rows(before));

        HashSet<string> personal = (await datasets.PersonalAsync([workflow], ct)).GetValueOrDefault(workflow) ?? [];
        var items = new List<MeasureChange>();
        foreach (var key in before.Keys.Union(after.Keys))
        {
            (string dimension, string value, string measure) = key;
            if (dimension.Length == 0 && value.Length == 0 && measure.Length == 0) continue;
            if (personal.Contains(dimension) || personal.Contains(measure)) continue;
            (long N, double Sum)? b = before.TryGetValue(key, out var bv) && bv.N > 0 ? bv : null;
            (long N, double Sum)? a = after.TryGetValue(key, out var av) && av.N > 0 ? av : null;
            long bn = b?.N ?? 0, an = a?.N ?? 0;
            double? bMean = measure.Length == 0 || b is null ? null : b.Value.Sum / b.Value.N;
            double? aMean = measure.Length == 0 || a is null ? null : a.Value.Sum / a.Value.N;
            double score;
            if (measure.Length == 0)
            {
                if (Math.Abs(an - bn) < minRows) continue;
                score = Math.Abs(an - bn) / (double)Math.Max(bn, 1);
            }
            else
            {
                if (an < minRows || bn < minRows || aMean is null || bMean is null) continue;
                score = Math.Abs(aMean.Value - bMean.Value) / Math.Max(Math.Abs(bMean.Value), 1e-9);
            }
            if (score <= 0) continue;
            items.Add(new MeasureChange(dimension, value, measure, b?.N, bMean, a?.N, aMean, score));
        }
        return new MeasureChangeList(previous, current, [.. items
            .OrderByDescending(i => i.Score)
            .ThenBy(i => i.Dimension, StringComparer.Ordinal).ThenBy(i => i.Value, StringComparer.Ordinal).ThenBy(i => i.Measure, StringComparer.Ordinal)
            .Take(limit)]);
    }

    /// <summary>The measures of the workflow's deduped runs added up over the days: the last run's, or the others'.</summary>
    private async Task<Dictionary<(string, string, string), (long N, double Sum)>> TotalsAsync(string workflow, string last, bool exclude, CancellationToken ct)
    {
        var rows = await db.RunMeasures.AsNoTracking()
            .Where(m => m.Workflow == workflow && (exclude ? m.RunId != last : m.RunId == last)
                && db.Runs.Any(r => r.RunId == m.RunId && r.Dedupe == DedupeStates.Done))
            .GroupBy(m => new { m.Dimension, m.Value, m.Measure })
            .Select(g => new { g.Key.Dimension, g.Key.Value, g.Key.Measure, N = g.Sum(m => m.N), Sum = g.Sum(m => m.Sum) })
            .ToListAsync(ct);
        return rows.ToDictionary(r => (r.Dimension, r.Value, r.Measure), r => (r.N, r.Sum));
    }

    private static long Rows(Dictionary<(string, string, string), (long N, double Sum)> totals) =>
        totals.TryGetValue(("", "", ""), out var t) ? t.N : 0;

    private static void Add(Dictionary<(string, string, string), (long N, double Sum)> to, string d, string v, string m, long n, double sum)
    {
        var key = (d, v, m);
        (long N, double Sum) cur = to.GetValueOrDefault(key);
        to[key] = (cur.N + n, cur.Sum + sum);
    }
}
