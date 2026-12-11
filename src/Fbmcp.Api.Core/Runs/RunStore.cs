// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using Fbmcp.Api.Core.Json;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.Core.Runs;

/// <summary>Creating and locking runs, and writing summary rows. Callers hold a transaction.</summary>
internal static class RunStore
{
    /// <summary>Inserts the run when it is not there (race-free) and returns its agent id without locking the row.</summary>
    public static async Task<string> EnsureExistsAsync(FbmcpDbContext db, Run proposed, CancellationToken ct)
    {
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO runs (run_id, origin, work_id, cycle_id, agent_id, workflow_id, revision, config_hash,
                              row_count, status, last_seq, created_at, first_event_at, last_event_at)
            VALUES ({proposed.RunId}, {proposed.Origin}, {proposed.WorkId}, {proposed.CycleId}, {proposed.AgentId},
                    {proposed.WorkflowId}, {proposed.Revision}, {proposed.ConfigHash}, 0, {proposed.Status}, 0,
                    {proposed.CreatedAt}, {proposed.FirstEventAt}, {proposed.LastEventAt})
            ON CONFLICT (run_id) DO NOTHING
            """, ct);
        return await db.Runs.AsNoTracking().Where(r => r.RunId == proposed.RunId).Select(r => r.AgentId).FirstAsync(ct);
    }

    /// <summary>
    /// Atomically adds ingested row counts at the end of a transaction so concurrent COPYs do not serialize. The event
    /// times show that the run is still sending (docs/features/runs.md).
    /// </summary>
    public static Task RecordIngestAsync(
        FbmcpDbContext db, string runId, int rowCount, long? revision, string configHash, string cycleId, DateTimeOffset now, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync($"""
            UPDATE runs SET
                row_count = row_count + {rowCount},
                first_event_at = COALESCE(first_event_at, {now}),
                last_event_at = GREATEST(last_event_at, {now}),
                revision = COALESCE(revision, {revision}),
                config_hash = COALESCE(config_hash, {configHash}),
                cycle_id = CASE WHEN cycle_id IS NULL AND {cycleId} <> '' THEN {cycleId} ELSE cycle_id END
            WHERE run_id = {runId}
            """, ct);

    /// <summary>Inserts the run when it is not there (race-free), then locks and returns it.</summary>
    public static async Task<Run> EnsureLockedAsync(FbmcpDbContext db, Run proposed, CancellationToken ct)
    {
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO runs (run_id, origin, work_id, cycle_id, agent_id, workflow_id, revision, config_hash,
                              row_count, status, last_seq, created_at, first_event_at, last_event_at)
            VALUES ({proposed.RunId}, {proposed.Origin}, {proposed.WorkId}, {proposed.CycleId}, {proposed.AgentId},
                    {proposed.WorkflowId}, {proposed.Revision}, {proposed.ConfigHash}, 0, {proposed.Status}, 0,
                    {proposed.CreatedAt}, {proposed.FirstEventAt}, {proposed.LastEventAt})
            ON CONFLICT (run_id) DO NOTHING
            """, ct);
        return (await db.Runs.FromSql($"SELECT * FROM runs WHERE run_id = {proposed.RunId} FOR UPDATE").ToListAsync(ct)).First();
    }

    /// <summary>Inserts or updates one summary row, keyed by run and group (docs/features/summaries.md).</summary>
    public static Task UpsertSummaryAsync(FbmcpDbContext db, RunSummary s, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync($"""
            INSERT INTO run_summaries (run_id, group_key, group_values, terminal, workflow, workflow_revision, config_hash,
                                       instance, cycle_id, matched, first_ts, last_ts, source, received_at)
            VALUES ({s.RunId}, {s.GroupKey}, {s.GroupValues}::jsonb, {s.Terminal}, {s.Workflow}, {s.WorkflowRevision},
                    {s.ConfigHash}, {s.Instance}, {s.CycleId}, {s.Matched}, {s.FirstTs}, {s.LastTs}, {s.Source}, {s.ReceivedAt})
            ON CONFLICT (run_id, group_key) DO UPDATE SET
                group_values = EXCLUDED.group_values, terminal = EXCLUDED.terminal, matched = EXCLUDED.matched,
                first_ts = EXCLUDED.first_ts, last_ts = EXCLUDED.last_ts, source = EXCLUDED.source,
                received_at = EXCLUDED.received_at,
                workflow_revision = COALESCE(EXCLUDED.workflow_revision, run_summaries.workflow_revision),
                config_hash = CASE WHEN EXCLUDED.config_hash = '' THEN run_summaries.config_hash ELSE EXCLUDED.config_hash END
            """, ct);

    /// <summary>Inserts or updates one category row, keyed by run, name, value and day (docs/features/categories.md).</summary>
    public static Task UpsertCategoryAsync(FbmcpDbContext db, RunCategory c, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync($"""
            INSERT INTO run_categories (run_id, name, value, day, workflow, workflow_revision, config_hash,
                                        instance, cycle_id, matched, first_ts, last_ts, source, received_at)
            VALUES ({c.RunId}, {c.Name}, {c.Value}, {c.Day}, {c.Workflow}, {c.WorkflowRevision},
                    {c.ConfigHash}, {c.Instance}, {c.CycleId}, {c.Matched}, {c.FirstTs}, {c.LastTs}, {c.Source}, {c.ReceivedAt})
            ON CONFLICT (run_id, name, value, day) DO UPDATE SET
                matched = EXCLUDED.matched,
                first_ts = EXCLUDED.first_ts, last_ts = EXCLUDED.last_ts, source = EXCLUDED.source,
                received_at = EXCLUDED.received_at,
                workflow_revision = COALESCE(EXCLUDED.workflow_revision, run_categories.workflow_revision),
                config_hash = CASE WHEN EXCLUDED.config_hash = '' THEN run_categories.config_hash ELSE EXCLUDED.config_hash END
            """, ct);

    /// <summary>Inserts or updates one rule summary row, keyed by run, rule, outcome, terminal and day (docs/features/rules.md).</summary>
    public static Task UpsertRuleSummaryAsync(FbmcpDbContext db, RunRuleSummary r, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync($"""
            INSERT INTO run_rule_summaries (run_id, rule, outcome, terminal, day, workflow, workflow_revision, config_hash,
                                            instance, cycle_id, count, dur_count, dur_sum_ms, dur_min_ms, dur_max_ms, sketch,
                                            first_ts, last_ts, source, received_at)
            VALUES ({r.RunId}, {r.Rule}, {r.Outcome}, {r.Terminal}, {r.Day}, {r.Workflow}, {r.WorkflowRevision}, {r.ConfigHash},
                    {r.Instance}, {r.CycleId}, {r.Count}, {r.DurCount}, {r.DurSumMs}, {r.DurMinMs}, {r.DurMaxMs}, {r.Sketch}::jsonb,
                    {r.FirstTs}, {r.LastTs}, {r.Source}, {r.ReceivedAt})
            ON CONFLICT (run_id, rule, outcome, terminal, day) DO UPDATE SET
                count = EXCLUDED.count, dur_count = EXCLUDED.dur_count, dur_sum_ms = EXCLUDED.dur_sum_ms,
                dur_min_ms = EXCLUDED.dur_min_ms, dur_max_ms = EXCLUDED.dur_max_ms, sketch = EXCLUDED.sketch,
                first_ts = EXCLUDED.first_ts, last_ts = EXCLUDED.last_ts, source = EXCLUDED.source,
                received_at = EXCLUDED.received_at,
                workflow_revision = COALESCE(EXCLUDED.workflow_revision, run_rule_summaries.workflow_revision),
                config_hash = CASE WHEN EXCLUDED.config_hash = '' THEN run_rule_summaries.config_hash ELSE EXCLUDED.config_hash END
            """, ct);

    /// <summary>A summary row from its group values and counts.</summary>
    public static RunSummary Summary(
        string runId, JsonObject group, long matched, DateTimeOffset? first, DateTimeOffset? last,
        string workflow, long? revision, string configHash, string instance, string cycleId, string source, DateTimeOffset now)
    {
        string groupJson = CanonicalJson.ToText(group);
        return new RunSummary
        {
            RunId = runId,
            GroupKey = CanonicalJson.Sha256Hex(groupJson),
            GroupValues = groupJson,
            Terminal = group.TryGetPropertyValue("terminal", out JsonNode? t) ? JsonValues.String(t) : null,
            Workflow = workflow,
            WorkflowRevision = revision,
            ConfigHash = configHash,
            Instance = instance,
            CycleId = cycleId,
            Matched = matched,
            FirstTs = first,
            LastTs = last,
            Source = source,
            ReceivedAt = now,
        };
    }
}
