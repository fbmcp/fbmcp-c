// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using Fbmcp.Api.Core.Agents;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Fbmcp.Api.Core.Runs;

/// <summary>What a source call came to.</summary>
internal enum SourceOutcome
{
    Ok,
    Invalid,
    Forbidden,
    NotFound,

    /// <summary>Another agent reads the source now (lease), or fbmcp-c has not stored every row of the run yet (save).</summary>
    Conflict,

    /// <summary>The run does not hold the read lease any more: another agent took it after it ended.</summary>
    LeaseLost,
}

/// <summary>The stored cursor and the lease, as the agent and operators see them.</summary>
internal sealed record SourceState(
    string WorkflowId, string? Fingerprint, string? Cursor, string? CursorRunId, string? CursorAgentId, DateTimeOffset? SavedAt,
    string? LeaseAgentId, string? LeaseRunId, DateTimeOffset? LeaseUntil)
{
    public static SourceState Of(SourceCursor c) => new(
        c.WorkflowId, c.Fingerprint, c.Cursor, c.CursorRunId, c.CursorAgentId, c.SavedAt, c.LeaseAgentId, c.LeaseRunId, c.LeaseUntil);
}

internal sealed record SourceResult(SourceOutcome Outcome, SourceState? State = null, string? Error = null);

/// <summary>
/// The cursor and read lease of each workflow that reads an API or a database (docs/features/sources.md). A run takes
/// the lease before it reads, so no two runs read the same source at once, and stores its cursor once every row it
/// sent is stored, which also ends the lease. Only the lease holder stores a cursor, and it started from the stored
/// one, so a cursor never moves back.
/// </summary>
internal sealed class SourceCursors(FbmcpDbContext db, IOptions<SourcesOptions> options, TimeProvider time)
{
    public const int MaxCursorBytes = 4 * 1024 * 1024;

    /// <summary>Takes or renews the read lease for <paramref name="runId"/>, and returns the stored cursor.</summary>
    public async Task<SourceResult> TakeLeaseAsync(string agentId, string workflowId, string? runId, CancellationToken ct)
    {
        if (await CheckAsync(agentId, workflowId, runId, ct) is { } refused) return refused;
        DateTimeOffset now = time.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        SourceCursor row = await LockAsync(workflowId, ct);
        // Only the run that holds a live lease renews it. Another run waits, even of the same agent: `fbmcp run`
        // next to `fbmcp serve` is a second process with the same agent id.
        if (row.LeaseRunId is { } holder && holder != runId && row.LeaseUntil > now)
        {
            return new SourceResult(SourceOutcome.Conflict, SourceState.Of(row),
                $"run {holder} of agent '{row.LeaseAgentId}' reads this source until {row.LeaseUntil:O}");
        }
        row.LeaseAgentId = agentId;
        row.LeaseRunId = runId;
        row.LeaseUntil = now.AddSeconds(Math.Max(30, options.Value.LeaseSeconds));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new SourceResult(SourceOutcome.Ok, SourceState.Of(row));
    }

    /// <summary>
    /// Stores the cursor of a run that read the source to the end, and ends its lease. With <paramref name="rows"/>,
    /// only once fbmcp-c stored that many of the run's rows (409 until then: the agent retries).
    /// </summary>
    public async Task<SourceResult> SaveAsync(
        string agentId, string workflowId, string? runId, string? fingerprint, string? cursor, long? rows, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(fingerprint) || fingerprint.Length > 64 || string.IsNullOrEmpty(cursor)
            || System.Text.Encoding.UTF8.GetByteCount(cursor) > MaxCursorBytes || rows is < 0)
        {
            return new SourceResult(SourceOutcome.Invalid, Error: "the body must be {\"runId\", \"fingerprint\" (at most 64 characters), \"cursor\", \"rows\"?}");
        }
        if (await CheckAsync(agentId, workflowId, runId, ct) is { } refused) return refused;
        DateTimeOffset now = time.GetUtcNow();
        string owner = await RunStore.EnsureExistsAsync(db, new Run
        {
            RunId = runId!,
            Origin = RunOrigins.Local,
            AgentId = agentId,
            WorkflowId = workflowId,
            Status = RunStatus.Running,
            CreatedAt = now,
        }, ct);
        if (owner != agentId)
        {
            return new SourceResult(SourceOutcome.Forbidden, Error: "the run belongs to another agent");
        }
        Run run = await db.Runs.AsNoTracking().SingleAsync(r => r.RunId == runId, ct);
        if (run.WorkflowId != workflowId)
        {
            return new SourceResult(SourceOutcome.Invalid, Error: "the run belongs to another workflow");
        }
        if (rows is { } expected && run.RowCount != expected)
        {
            return new SourceResult(SourceOutcome.Conflict, Error: $"fbmcp-c stored {run.RowCount} of the run's {expected} rows");
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        SourceCursor row = await LockAsync(workflowId, ct);
        if (row.LeaseRunId != runId && row.CursorRunId == runId && row.Cursor == cursor && row.Fingerprint == fingerprint)
        {
            return new SourceResult(SourceOutcome.Ok, SourceState.Of(row)); // A retry of a save that was stored.
        }
        if (row.LeaseRunId != runId)
        {
            // Its lease ended and another read began: that read started from the old cursor, so this one must not
            // move it under its feet. The rows of this run stay; the next read may bring some again.
            return new SourceResult(SourceOutcome.LeaseLost, SourceState.Of(row), "the run does not hold the source's read lease any more");
        }
        // No run id order: agents' clocks differ, and the lease already orders the reads.
        row.Fingerprint = fingerprint;
        row.Cursor = cursor;
        row.CursorRunId = runId;
        row.CursorAgentId = agentId;
        row.SavedAt = now;
        row.LeaseAgentId = null;
        row.LeaseRunId = null;
        row.LeaseUntil = null;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new SourceResult(SourceOutcome.Ok, SourceState.Of(row));
    }

    /// <summary>Ends the lease of a run that stores no cursor (it failed or was cancelled). A repeat changes nothing.</summary>
    public async Task<SourceResult> ReleaseAsync(string agentId, string workflowId, string? runId, CancellationToken ct)
    {
        if (await CheckAsync(agentId, workflowId, runId, ct) is { } refused) return refused;
        await db.SourceCursors.Where(c => c.WorkflowId == workflowId && c.LeaseRunId == runId && c.LeaseAgentId == agentId)
            .ExecuteUpdateAsync(u => u
                .SetProperty(c => c.LeaseAgentId, (string?)null)
                .SetProperty(c => c.LeaseRunId, (string?)null)
                .SetProperty(c => c.LeaseUntil, (DateTimeOffset?)null), ct);
        return new SourceResult(SourceOutcome.Ok);
    }

    /// <summary>The stored state of a workflow, for operators. Null when nothing was stored.</summary>
    public async Task<SourceState?> GetAsync(string workflowId, CancellationToken ct) =>
        await db.SourceCursors.AsNoTracking().Where(c => c.WorkflowId == workflowId).Select(c => SourceState.Of(c)).FirstOrDefaultAsync(ct);

    /// <summary>
    /// Forgets the cursor, so the next read starts from the beginning. Conflict while a read holds the lease: its save
    /// would put a cursor back. NotFound when there is no cursor.
    /// </summary>
    public async Task<SourceOutcome> ResetAsync(string workflowId, CancellationToken ct)
    {
        DateTimeOffset now = time.GetUtcNow();
        if (await db.SourceCursors.AsNoTracking().AnyAsync(c => c.WorkflowId == workflowId && c.LeaseRunId != null && c.LeaseUntil > now, ct))
        {
            return SourceOutcome.Conflict;
        }
        int n = await db.SourceCursors.Where(c => c.WorkflowId == workflowId && c.Cursor != null && (c.LeaseRunId == null || c.LeaseUntil <= now))
            .ExecuteUpdateAsync(u => u
                .SetProperty(c => c.Fingerprint, (string?)null)
                .SetProperty(c => c.Cursor, (string?)null)
                .SetProperty(c => c.CursorRunId, (string?)null)
                .SetProperty(c => c.CursorAgentId, (string?)null)
                .SetProperty(c => c.SavedAt, (DateTimeOffset?)null), ct);
        return n > 0 ? SourceOutcome.Ok : SourceOutcome.NotFound;
    }

    /// <summary>True when the latest config of the workflow reads a source.</summary>
    public async Task<bool> ReadsSourceAsync(string workflowId, CancellationToken ct)
    {
        string? config = await (
            from w in db.Workflows.AsNoTracking()
            join r in db.WorkflowRevisions.AsNoTracking() on new { Id = w.Id, Rev = w.LatestRevision } equals new { Id = r.WorkflowId, Rev = r.Revision }
            where w.Id == workflowId
            select r.Config).FirstOrDefaultAsync(ct);
        return config is not null && JsonNode.Parse(config) is JsonObject o && o["source"] is JsonObject;
    }

    private async Task<SourceResult?> CheckAsync(string agentId, string workflowId, string? runId, CancellationToken ct)
    {
        if (!Ids.IsWorkflowId(workflowId) || !Ids.IsUlid(runId))
        {
            return new SourceResult(SourceOutcome.Invalid, Error: "needs a workflow id and the run's id (a ULID)");
        }
        if (!await AgentWorkflows.ServesAsync(db, agentId, workflowId, ct))
        {
            return new SourceResult(SourceOutcome.Forbidden, Error: "the workflow is not one this agent registered");
        }
        if (!await ReadsSourceAsync(workflowId, ct))
        {
            return new SourceResult(SourceOutcome.Invalid, Error: $"workflow '{workflowId}' does not read a source");
        }
        return null;
    }

    /// <summary>The workflow's row, created when missing and locked until the transaction ends.</summary>
    private async Task<SourceCursor> LockAsync(string workflowId, CancellationToken ct)
    {
        await db.Database.ExecuteSqlAsync($"INSERT INTO source_cursors (workflow_id) VALUES ({workflowId}) ON CONFLICT (workflow_id) DO NOTHING", ct);
        return await db.SourceCursors.FromSql($"SELECT * FROM source_cursors WHERE workflow_id = {workflowId} FOR UPDATE").SingleAsync(ct);
    }
}
