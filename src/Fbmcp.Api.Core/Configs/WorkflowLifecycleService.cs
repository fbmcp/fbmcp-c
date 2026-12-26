// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.Core.Configs;

internal enum WorkflowDeleteOutcome
{
    Deleted,
    NotFound,
    ActiveRuns,
}

internal sealed record WorkflowDeleteResult(
    WorkflowDeleteOutcome Outcome,
    IReadOnlyList<string>? DetachedAgents = null);

/// <summary>Deletes a workflow definition and detaches it from agents without wiping ingested historical events.</summary>
internal sealed class WorkflowLifecycleService(FbmcpDbContext db)
{
    private static readonly string[] ActiveRunStatuses = ["running", "starting", "queued"];

    /// <summary>Deletes a workflow definition, its revisions, retention policy, queued work items, and agent assignments. Stored events and runs are preserved.</summary>
    public async Task<WorkflowDeleteResult> DeleteWorkflowAsync(string workflowId, CancellationToken ct)
    {
        if (!await db.Workflows.AnyAsync(w => w.Id == workflowId, ct).ConfigureAwait(false))
        {
            return new WorkflowDeleteResult(WorkflowDeleteOutcome.NotFound);
        }
        if (await db.Runs.AnyAsync(r => r.WorkflowId == workflowId && ActiveRunStatuses.Contains(r.Status), ct).ConfigureAwait(false))
        {
            return new WorkflowDeleteResult(WorkflowDeleteOutcome.ActiveRuns);
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

        List<Agent> assigned = await db.Agents.Where(a => a.Workflows.Contains(workflowId)).ToListAsync(ct).ConfigureAwait(false);
        List<string> detached = [];
        foreach (Agent agent in assigned)
        {
            agent.Workflows = [.. agent.Workflows.Where(w => !string.Equals(w, workflowId, StringComparison.Ordinal))];
            detached.Add(agent.Id);
        }
        if (assigned.Count > 0)
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        await db.WorkItems.Where(w => w.WorkflowId == workflowId).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await db.WorkflowRetentionPolicies.Where(p => p.WorkflowId == workflowId).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await db.WorkflowRevisions.Where(r => r.WorkflowId == workflowId).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await db.Workflows.Where(w => w.Id == workflowId).ExecuteDeleteAsync(ct).ConfigureAwait(false);

        await tx.CommitAsync(ct).ConfigureAwait(false);
        return new WorkflowDeleteResult(WorkflowDeleteOutcome.Deleted, detached);
    }
}
