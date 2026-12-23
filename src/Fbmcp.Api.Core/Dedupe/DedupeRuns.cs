// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Api.Core.Configs;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.Core.Dedupe;

/// <summary>What happens to a run of a dedupe workflow when it ends, and to rows that arrive after.</summary>
internal static class DedupeRuns
{
    /// <summary>Whether the workflow's latest revision is a dedupe workflow.</summary>
    public static async Task<bool> IsDedupeAsync(FbmcpDbContext db, string workflow, CancellationToken ct) =>
        DedupeSpec.IsDedupe((await new Datasets(db).OfAsync([workflow], ct)).GetValueOrDefault(workflow));

    /// <summary>
    /// A run of a dedupe workflow has ended (<paramref name="run"/>'s status is set): a failed or cancelled run keeps
    /// nothing, so a half-read export never counts; any other (succeeded, partly succeeded) waits for the dedupe job.
    /// Returns false, and does nothing, for other workflows. The caller saves.
    /// </summary>
    public static async Task<bool> EndAsync(FbmcpDbContext db, Run run, DateTimeOffset now, CancellationToken ct)
    {
        if (!await IsDedupeAsync(db, run.WorkflowId, ct)) return false;
        if (run.Status is not ("failed" or "cancelled"))
        {
            if (run.Dedupe != DedupeStates.Dropped) DedupeService.MarkPending(run, now);
            return true;
        }
        await DeleteDataAsync(db, [run.RunId], ct);
        run.Dedupe = DedupeStates.Dropped;
        run.DedupeAt = now;
        run.RowCount = 0;
        return true;
    }

    /// <summary>
    /// Rows reached a run of a dedupe workflow after it ended: it waits (again), so they are deduped too, also when the
    /// job is going over it right now. Rows of a dropped run are deleted by the next job run (<see cref="DedupeService"/>).
    /// </summary>
    public static Task<int> ReopenAsync(FbmcpDbContext db, string runId, DateTimeOffset now, CancellationToken ct) =>
        db.Runs.Where(r => r.RunId == runId && (r.Dedupe == DedupeStates.Done || r.Dedupe == DedupeStates.Pending))
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Dedupe, DedupeStates.Pending).SetProperty(r => r.DedupeAt, now), ct);

    /// <summary>Deletes everything stored for these runs: rows, rollups, totals and rule data. The run records stay.</summary>
    public static async Task DeleteDataAsync(FbmcpDbContext db, string[] runIds, CancellationToken ct)
    {
        if (runIds.Length == 0) return;
        await db.Database.ExecuteSqlAsync($"""
            WITH s AS (DELETE FROM row_segments WHERE run_id = ANY(CAST({runIds} AS bpchar[]))),
                 r1 AS (DELETE FROM row_rollup_1m WHERE run_id = ANY(CAST({runIds} AS bpchar[]))),
                 r2 AS (DELETE FROM row_rollup_num_1m WHERE run_id = ANY(CAST({runIds} AS bpchar[]))),
                 r3 AS (DELETE FROM rule_rollup_1m WHERE run_id = ANY(CAST({runIds} AS bpchar[]))),
                 m AS (DELETE FROM run_summaries WHERE run_id = ANY(CAST({runIds} AS bpchar[]))),
                 k AS (DELETE FROM run_categories WHERE run_id = ANY(CAST({runIds} AS bpchar[]))),
                 e AS (DELETE FROM run_measures WHERE run_id = ANY(CAST({runIds} AS bpchar[]))),
                 d AS (DELETE FROM run_subject_dims WHERE run_id = ANY(CAST({runIds} AS bpchar[]))),
                 h AS (DELETE FROM row_history WHERE run_id = ANY(CAST({runIds} AS bpchar[])))
            DELETE FROM run_rule_summaries WHERE run_id = ANY(CAST({runIds} AS bpchar[]))
            """, ct);
    }
}
