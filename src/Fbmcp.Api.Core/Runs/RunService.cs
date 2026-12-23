// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using Fbmcp.Api.Core.Ingest;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.Core.Runs;

internal sealed record IncomingEvent(long Seq, string Type, DateTimeOffset Time, JsonObject Data);

internal enum EventsOutcome
{
    Accepted,
    Forbidden,
    NotFound,
}

/// <summary>Run events and results (docs/features/runs.md).</summary>
internal sealed class RunService(FbmcpDbContext db, TimeProvider time)
{
    public const string ResultType = "run.result";

    public async Task<EventsOutcome> PostEventsAsync(string runId, string agentId, string workId, IReadOnlyList<IncomingEvent> events, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(events);
        DateTimeOffset now = time.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        WorkItem? work = await db.WorkItems.AsNoTracking().FirstOrDefaultAsync(w => w.WorkId == workId, ct);
        if (work is null)
        {
            return EventsOutcome.NotFound;
        }
        if (work.ClaimedBy != agentId)
        {
            return EventsOutcome.Forbidden;
        }
        Run run = await RunStore.EnsureLockedAsync(db, new Run
        {
            RunId = runId,
            Origin = RunOrigins.Work,
            WorkId = workId,
            AgentId = agentId,
            WorkflowId = work.WorkflowId,
            Revision = work.Revision,
            Status = RunStatus.Running,
            CreatedAt = now,
            FirstEventAt = now,
            LastEventAt = now,
        }, ct);
        if (run.AgentId != agentId || (run.WorkId is not null && run.WorkId != workId))
        {
            return EventsOutcome.Forbidden;
        }
        if (run.WorkId is null)
        {
            // Rows came first (ingest created the run); now we know it is remote work.
            run.WorkId = workId;
            run.Origin = RunOrigins.Work;
        }
        run.FirstEventAt ??= now;
        run.LastEventAt = now;

        if (work.RunId is null)
        {
            // Link the work item as soon as the first event arrives so the portal can follow the live run stream.
            await db.WorkItems
                .Where(w => w.WorkId == work.WorkId && w.RunId == null)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(w => w.RunId, runId)
                    .SetProperty(w => w.UpdatedAt, now), ct);
        }

        if (events.Count > 0)
        {
            long[] seqs = events.Select(e => e.Seq).ToArray();
            string[] types = events.Select(e => e.Type).ToArray();
            DateTimeOffset[] times = events.Select(e => e.Time.ToUniversalTime()).ToArray();
            string[] data = events.Select(e => e.Data.ToJsonString()).ToArray();
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO run_events (run_id, seq, type, time, data, received_at)
                SELECT {runId}, s, t, tm, d::jsonb, {now}
                FROM unnest({seqs}::bigint[], {types}::text[], {times}::timestamptz[], {data}::text[]) AS x(s, t, tm, d)
                ON CONFLICT (run_id, seq) DO NOTHING
                """, ct);
            run.LastSeq = Math.Max(run.LastSeq, seqs.Max());
        }

        if (events.LastOrDefault(e => e.Type == ResultType) is { } result)
        {
            await ApplyResultAsync(run, work, result.Data, now, ct);
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return EventsOutcome.Accepted;
    }

    private async Task ApplyResultAsync(Run run, WorkItem work, JsonObject data, DateTimeOffset now, CancellationToken ct)
    {
        run.Result = data.ToJsonString();
        run.Status = JsonValues.String(JsonValues.Get(data, "status")) ?? RunStatus.Unknown;
        run.FinishedAt = JsonValues.Time(JsonValues.Get(data, "finishedAt")) ?? now;
        run.Revision = JsonValues.Long(JsonValues.Get(data, "revision")) ?? run.Revision;
        run.ConfigHash = JsonValues.String(JsonValues.Get(data, "configHash")) ?? run.ConfigHash;
        string? cycle = JsonValues.String(JsonValues.Get(data, "cycleId"));
        run.CycleId = string.IsNullOrEmpty(cycle) ? run.CycleId : cycle;

        // The work item keeps the first result it gets (5.5).
        await db.WorkItems
            .Where(w => w.WorkId == work.WorkId && w.Status != WorkStatus.Finished)
            .ExecuteUpdateAsync(s => s
                .SetProperty(w => w.Status, WorkStatus.Finished)
                .SetProperty(w => w.ResultStatus, run.Status)
                .SetProperty(w => w.RunId, run.RunId)
                .SetProperty(w => w.FinishedAt, now)
                .SetProperty(w => w.LeaseId, (string?)null)
                .SetProperty(w => w.LeaseExpiresAt, (DateTimeOffset?)null)
                .SetProperty(w => w.OfferedTo, (string?)null)
                .SetProperty(w => w.OfferedUntil, (DateTimeOffset?)null)
                .SetProperty(w => w.UpdatedAt, now), ct);

        // A dedupe workflow's summary, categories and rule summaries are computed by fbmcp-c from the rows it keeps; a
        // failed run's rows go.
        bool dedupe = await Dedupe.DedupeRuns.EndAsync(db, run, now, ct);
        if (!dedupe && JsonValues.Get(data, "summary") is JsonArray summary)
        {
            string instance = JsonValues.String(JsonValues.Get(data, "instanceId")) ?? run.AgentId;
            foreach (JsonObject entry in summary.OfType<JsonObject>())
            {
                JsonObject group = JsonValues.Get(entry, "group") as JsonObject ?? [];
                RunSummary s = RunStore.Summary(
                    run.RunId, (JsonObject)group.DeepClone(),
                    JsonValues.Long(JsonValues.Get(entry, "matched")) ?? 0,
                    JsonValues.Time(JsonValues.Get(entry, "firstTs")),
                    JsonValues.Time(JsonValues.Get(entry, "lastTs")),
                    run.WorkflowId, run.Revision, run.ConfigHash ?? "", instance, run.CycleId ?? "", SummarySources.Result, now);
                await RunStore.UpsertSummaryAsync(db, s, ct);
            }
        }

        // Rule summaries (docs/features/rules.md); an invalid entry is skipped, the rest of the result still counts.
        if (!dedupe && JsonValues.Get(data, "rules") is JsonObject rules && JsonValues.Get(rules, "summary") is JsonArray ruleSummary)
        {
            string instance = JsonValues.String(JsonValues.Get(data, "instanceId")) ?? run.AgentId;
            foreach (JsonObject entry in ruleSummary.OfType<JsonObject>())
            {
                if (Rules.RuleSummaryInput.Read(entry, reporter: false, run.RunId, SummarySources.Result, now) is not { } r) continue;
                r.Workflow = run.WorkflowId;
                r.WorkflowRevision = run.Revision;
                r.ConfigHash = run.ConfigHash ?? "";
                r.Instance = instance;
                r.CycleId = run.CycleId ?? "";
                await RunStore.UpsertRuleSummaryAsync(db, r, ct);
            }
        }

        if (!dedupe && JsonValues.Get(data, "categories") is JsonArray categories)
        {
            string instance = JsonValues.String(JsonValues.Get(data, "instanceId")) ?? run.AgentId;
            foreach (JsonObject entry in categories.OfType<JsonObject>())
            {
                string name = JsonValues.String(JsonValues.Get(entry, "name")) ?? "";
                string value = IngestService.CategoryValue(JsonValues.String(JsonValues.Get(entry, "value")));
                if (name.Length == 0 || value.Length == 0) continue;
                var c = new RunCategory
                {
                    RunId = run.RunId,
                    Name = name,
                    Value = value,
                    Day = IngestService.CategoryDay(JsonValues.String(JsonValues.Get(entry, "day"))),
                    Workflow = run.WorkflowId,
                    WorkflowRevision = run.Revision,
                    ConfigHash = run.ConfigHash ?? "",
                    Instance = instance,
                    CycleId = run.CycleId ?? "",
                    Matched = JsonValues.Long(JsonValues.Get(entry, "matched")) ?? 0,
                    FirstTs = JsonValues.Time(JsonValues.Get(entry, "firstTs")),
                    LastTs = JsonValues.Time(JsonValues.Get(entry, "lastTs")),
                    Source = CategorySources.Result,
                    ReceivedAt = now,
                };
                await RunStore.UpsertCategoryAsync(db, c, ct);
            }
        }
    }
}
