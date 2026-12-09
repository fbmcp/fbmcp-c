// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Api.Core.Configs;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.Core.Measures;

/// <summary>One export of a snapshot workflow: its run, when it committed, and its rows.</summary>
internal sealed record ExportSide(string RunId, DateTimeOffset At, long Rows);

/// <summary>
/// One dimension value's measure in the last two exports. Measure "" is the row count (the means are null). Before or
/// after is null when the value was not in that export. <see cref="Score"/> is the relative change that ranks it.
/// </summary>
internal sealed record MeasureChange(
    string Dimension, string Value, string Measure, long? BeforeN, double? BeforeMean, long? AfterN, double? AfterMean, double Score);

internal sealed record MeasureChangeList(ExportSide? Previous, ExportSide? Current, IReadOnlyList<MeasureChange> Items);

/// <summary>
/// What changed between a snapshot workflow's current export and the one it replaced (docs/features/measures.md):
/// the current run's measures against the digest kept at commit (<c>snapshot_digests</c>). Personal fields are left out.
/// </summary>
internal sealed class MeasureChanges(FbmcpDbContext db, Datasets datasets)
{
    public async Task<MeasureChangeList> ListAsync(string workflow, long minRows, int limit, CancellationToken ct)
    {
        ExportSide? current = await db.Runs.AsNoTracking()
            .Where(r => r.WorkflowId == workflow && r.Snapshot == SnapshotStates.Committed)
            .OrderByDescending(r => r.RunId)
            .Select(r => new ExportSide(r.RunId, r.SnapshotAt ?? r.CreatedAt, r.RowCount))
            .FirstOrDefaultAsync(ct);
        ExportSide? previous = await db.SnapshotDigests.AsNoTracking()
            .Where(d => d.Workflow == workflow && d.Dimension == "" && d.Value == "" && d.Measure == "")
            .Select(d => new ExportSide(d.RunId, d.RunAt, d.N))
            .FirstOrDefaultAsync(ct);
        if (current is null || previous is null) return new MeasureChangeList(previous, current, []);

        string[] personal = [.. (await datasets.PersonalAsync([workflow], ct)).GetValueOrDefault(workflow) ?? []];
        List<MeasureChange> items = await db.Database.SqlQuery<MeasureChange>($"""
            WITH cur AS (
                SELECT m.dimension, m.value, m.measure, sum(m.n)::bigint AS n, sum(m.sum)::float8 AS sum
                FROM run_measures m
                WHERE m.run_id = {current.RunId} AND NOT (m.dimension = '' AND m.value = '' AND m.measure = '')
                GROUP BY m.dimension, m.value, m.measure),
            prev AS (
                SELECT d.dimension, d.value, d.measure, d.n, d.sum
                FROM snapshot_digests d
                WHERE d.workflow = {workflow} AND NOT (d.dimension = '' AND d.value = '' AND d.measure = '')),
            j AS (
                SELECT coalesce(c.dimension, p.dimension) AS dimension, coalesce(c.value, p.value) AS value,
                       coalesce(c.measure, p.measure) AS measure,
                       p.n AS before_n, p.sum / nullif(p.n, 0) AS before_mean,
                       c.n AS after_n, c.sum / nullif(c.n, 0) AS after_mean
                FROM cur c FULL OUTER JOIN prev p
                  ON c.dimension = p.dimension AND c.value = p.value AND c.measure = p.measure),
            s AS (
                SELECT j.*,
                    CASE WHEN j.measure = ''
                        THEN abs(coalesce(j.after_n, 0) - coalesce(j.before_n, 0))::float8 / greatest(coalesce(j.before_n, 0), 1)
                        ELSE abs(j.after_mean - j.before_mean) / greatest(abs(j.before_mean), 1e-9)
                    END AS score
                FROM j
                WHERE NOT (j.dimension = ANY({personal}) OR j.measure = ANY({personal}))
                  AND ((j.measure = '' AND abs(coalesce(j.after_n, 0) - coalesce(j.before_n, 0)) >= {minRows})
                    OR (j.measure <> '' AND coalesce(j.after_n, 0) >= {minRows} AND coalesce(j.before_n, 0) >= {minRows})))
            SELECT s.dimension AS "Dimension", s.value AS "Value", s.measure AS "Measure",
                   s.before_n AS "BeforeN", s.before_mean AS "BeforeMean", s.after_n AS "AfterN", s.after_mean AS "AfterMean",
                   s.score AS "Score"
            FROM s
            WHERE s.score > 0
            ORDER BY s.score DESC, s.dimension, s.value, s.measure
            LIMIT {limit}
            """).ToListAsync(ct);
        return new MeasureChangeList(previous, current, items);
    }
}
