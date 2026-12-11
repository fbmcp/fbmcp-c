// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using Fbmcp.Api.Core.Agents;
using Fbmcp.Api.Core.Configs;
using Fbmcp.Api.Core.Ingest;
using Fbmcp.Api.Core.Segments;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.Core.Runs;

/// <summary>
/// Snapshot workflows (docs/features/datasets.md): every run is the whole dataset. A run that commits replaces the
/// workflow's earlier runs: their rows, rollups, summaries, categories and rule data are deleted and they are marked
/// superseded. A run that aborts, or never ends, has its own data deleted, so the last snapshot stays whole. Run
/// records stay, so the Runs page keeps the history.
/// </summary>
internal sealed class Snapshots(FbmcpDbContext db, SegmentCatalog catalog, Datasets datasets, TimeProvider time)
{
    public const string Commit = "commit";
    public const string Abort = "abort";

    /// <summary>/ingest/snapshots: {"run_id", "instance", "workflow", "outcome": "commit"|"abort", "rows"?}.</summary>
    public async Task<IngestResult> EndAsync(string agentId, JsonObject body, CancellationToken ct)
    {
        string? runId = JsonValues.String(body["run_id"]);
        string? instance = JsonValues.String(body["instance"]);
        string? workflow = JsonValues.String(body["workflow"]);
        string? outcome = JsonValues.String(body["outcome"]);
        long? rows = body["rows"] is JsonValue rv && rv.TryGetValue(out long n) ? n : null;
        if (!Ids.IsUlid(runId) || string.IsNullOrEmpty(workflow) || outcome is not (Commit or Abort) || rows is < 0)
        {
            return new IngestResult(IngestOutcome.Invalid,
                Error: "the body must be {\"run_id\", \"instance\", \"workflow\", \"outcome\": \"commit\" or \"abort\", \"rows\"}");
        }
        if (instance != agentId || !await AgentWorkflows.ServesAsync(db, agentId, workflow, ct))
        {
            return new IngestResult(IngestOutcome.Forbidden, Error: "the run's instance is not this agent, or its workflow is not one this agent registered");
        }
        if (!Datasets.IsSnapshot((await datasets.OfAsync([workflow], ct)).GetValueOrDefault(workflow)))
        {
            return new IngestResult(IngestOutcome.Invalid, Error: $"workflow '{workflow}' is not in snapshot mode (dataset.mode)");
        }

        DateTimeOffset now = time.GetUtcNow();
        // A run with no rows (an empty sheet) is still a snapshot: it empties the workflow.
        string owner = await RunStore.EnsureExistsAsync(db, new Run
        {
            RunId = runId!,
            Origin = RunOrigins.Local,
            AgentId = agentId,
            WorkflowId = workflow,
            Status = RunStatus.Running,
            CreatedAt = now,
        }, ct);
        if (owner != agentId)
        {
            return new IngestResult(IngestOutcome.Forbidden, Error: "the run belongs to another agent");
        }

        IngestResult result;
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            // One snapshot change of a workflow at a time: two commits never delete each other's rows.
            await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({"snapshot:" + workflow}, 0))", ct);
            Run run = await db.Runs.SingleAsync(r => r.RunId == runId, ct);
            if (run.WorkflowId != workflow)
            {
                return new IngestResult(IngestOutcome.Invalid, Error: "the run belongs to another workflow");
            }
            result = outcome == Abort ? await AbortAsync(run, now, ct) : await CommitAsync(run, rows, now, ct);
            await tx.CommitAsync(ct);
        }
        catalog.Bump();
        return result;
    }

    private async Task<IngestResult> AbortAsync(Run run, DateTimeOffset now, CancellationToken ct)
    {
        if (run.Snapshot == SnapshotStates.Committed)
        {
            return new IngestResult(IngestOutcome.Invalid, Error: "the run is the committed snapshot; it cannot be aborted");
        }
        // Deleted again when it was superseded or aborted before: rows may have arrived since.
        await DeleteDataAsync([run.RunId], ct);
        run.Snapshot ??= SnapshotStates.Aborted;
        run.SnapshotAt = now;
        await db.SaveChangesAsync(ct);
        return new IngestResult(IngestOutcome.Stored);
    }

    private async Task<IngestResult> CommitAsync(Run run, long? rows, DateTimeOffset now, CancellationToken ct)
    {
        if (run.Snapshot == SnapshotStates.Committed)
        {
            return new IngestResult(IngestOutcome.Duplicate);
        }
        if (run.Snapshot is SnapshotStates.Superseded or SnapshotStates.Aborted)
        {
            // Too late: a newer run won, or the run was given up. Rows that arrived since are dropped too.
            await DeleteDataAsync([run.RunId], ct);
            return new IngestResult(IngestOutcome.Duplicate);
        }
        if (rows is { } expected && run.RowCount != expected)
        {
            return new IngestResult(IngestOutcome.Conflict, Error: $"fbmcp-c stored {run.RowCount} of the run's {expected} rows");
        }
        // Run ids are ULIDs: they sort by the time the run started on the agent. string.Compare is translated to SQL
        // (a plain comparison); ULIDs are upper-case letters and digits, which every collation orders the same way.
#pragma warning disable CA1309
        bool newerCommitted = await db.Runs.AnyAsync(r => r.WorkflowId == run.WorkflowId
            && r.Snapshot == SnapshotStates.Committed && string.Compare(r.RunId, run.RunId) > 0, ct);
        if (newerCommitted)
        {
            await DeleteDataAsync([run.RunId], ct);
            run.Snapshot = SnapshotStates.Superseded;
            run.SnapshotAt = now;
            await db.SaveChangesAsync(ct);
            return new IngestResult(IngestOutcome.Stored);
        }
        // Every older run goes, the committed one included; newer runs still in progress stay.
        List<Run> older = await db.Runs.Where(r => r.WorkflowId == run.WorkflowId && r.RunId != run.RunId
                && string.Compare(r.RunId, run.RunId) < 0
                && (r.Snapshot == null || r.Snapshot == SnapshotStates.Committed))
            .ToListAsync(ct);
#pragma warning restore CA1309
        if (older.Where(r => r.Snapshot == SnapshotStates.Committed).MaxBy(r => r.RunId, StringComparer.Ordinal) is { } replaced)
        {
            await KeepDigestAsync(replaced, ct);
        }
        await DeleteDataAsync([.. older.Select(r => r.RunId)], ct);
        foreach (Run r in older)
        {
            r.Snapshot = SnapshotStates.Superseded;
            r.SnapshotAt = now;
        }
        run.Snapshot = SnapshotStates.Committed;
        run.SnapshotAt = now;
        await db.SaveChangesAsync(ct);
        return new IngestResult(IngestOutcome.Stored, (int)Math.Min(int.MaxValue, run.RowCount));
    }

    /// <summary>
    /// Keeps what the replaced export held, before its data goes: its measures added up over the days, and its row
    /// count. The workflow's earlier digest is replaced; no rows and no sketches are kept.
    /// </summary>
    private async Task KeepDigestAsync(Run replaced, CancellationToken ct)
    {
        DateTimeOffset at = replaced.SnapshotAt ?? replaced.CreatedAt;
        // Two statements: within one, the insert would not see the delete and would clash on the same keys.
        await db.Database.ExecuteSqlAsync($"DELETE FROM snapshot_digests WHERE workflow = {replaced.WorkflowId}", ct);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO snapshot_digests (workflow, dimension, value, measure, run_id, run_at, n, sum)
            SELECT {replaced.WorkflowId}, m.dimension, m.value, m.measure, {replaced.RunId}, {at}, sum(m.n)::bigint, sum(m.sum)::float8
            FROM run_measures m
            WHERE m.run_id = {replaced.RunId} AND NOT (m.dimension = '' AND m.value = '' AND m.measure = '')
            GROUP BY m.dimension, m.value, m.measure
            UNION ALL
            SELECT {replaced.WorkflowId}, '', '', '', {replaced.RunId}, {at}, {replaced.RowCount}, 0
            """, ct);
    }

    /// <summary>
    /// Runs of snapshot workflows that never committed or aborted (the agent stopped) and started before
    /// <paramref name="before"/>, while a committed snapshot exists: their data is deleted and they are marked aborted.
    /// Also deletes data that reached an aborted or superseded run after it ended: a segment request still in its
    /// transaction when the abort or the newer commit came.
    /// </summary>
    public async Task<int> CleanStaleAsync(DateTimeOffset before, CancellationToken ct)
    {
        string[] snapshotWorkflows = [.. (await datasets.OfAsync(null, ct)).Where(d => Datasets.IsSnapshot(d.Value)).Select(d => d.Key)];
        if (snapshotWorkflows.Length == 0) return 0;
        List<Run> stale = await db.Runs.Where(r => snapshotWorkflows.Contains(r.WorkflowId) && r.Snapshot == null && r.CreatedAt < before
                && db.Runs.Any(c => c.WorkflowId == r.WorkflowId && c.Snapshot == SnapshotStates.Committed))
            .ToListAsync(ct);
        List<string> late = await db.Database.SqlQuery<string>($"""
            SELECT r.run_id AS "Value" FROM runs r
            WHERE r.workflow_id = ANY({snapshotWorkflows}) AND r.snapshot IN ('aborted', 'superseded')
              AND (EXISTS (SELECT 1 FROM row_segments s WHERE s.run_id = r.run_id)
                OR EXISTS (SELECT 1 FROM run_summaries m WHERE m.run_id = r.run_id)
                OR EXISTS (SELECT 1 FROM run_categories k WHERE k.run_id = r.run_id)
                OR EXISTS (SELECT 1 FROM run_measures e WHERE e.run_id = r.run_id)
                OR EXISTS (SELECT 1 FROM run_subject_dims d WHERE d.run_id = r.run_id))
            """).ToListAsync(ct);
        if (stale.Count == 0 && late.Count == 0) return 0;
        DateTimeOffset now = time.GetUtcNow();
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            await DeleteDataAsync([.. stale.Select(r => r.RunId), .. late.Select(id => id.TrimEnd())], ct);
            foreach (Run r in stale)
            {
                r.Snapshot = SnapshotStates.Aborted;
                r.SnapshotAt = now;
            }
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catalog.Bump();
        return stale.Count + late.Count;
    }

    /// <summary>Everything a run reported, but not the run record, its events or its ingest records.</summary>
    private async Task DeleteDataAsync(string[] runIds, CancellationToken ct)
    {
        if (runIds.Length == 0) return;
        await db.Database.ExecuteSqlAsync($"""
            WITH s AS (DELETE FROM row_segments WHERE run_id = ANY(CAST({runIds} AS bpchar[]))),
                 c AS (DELETE FROM row_rollup_1m WHERE run_id = ANY(CAST({runIds} AS bpchar[]))),
                 v AS (DELETE FROM row_rollup_num_1m WHERE run_id = ANY(CAST({runIds} AS bpchar[]))),
                 u AS (DELETE FROM rule_rollup_1m WHERE run_id = ANY(CAST({runIds} AS bpchar[]))),
                 m AS (DELETE FROM run_summaries WHERE run_id = ANY(CAST({runIds} AS bpchar[]))),
                 k AS (DELETE FROM run_categories WHERE run_id = ANY(CAST({runIds} AS bpchar[]))),
                 e AS (DELETE FROM run_measures WHERE run_id = ANY(CAST({runIds} AS bpchar[]))),
                 sd AS (DELETE FROM run_subject_dims WHERE run_id = ANY(CAST({runIds} AS bpchar[])))
            DELETE FROM run_rule_summaries WHERE run_id = ANY(CAST({runIds} AS bpchar[]))
            """, ct);
    }
}
