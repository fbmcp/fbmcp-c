// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.Core.Hygiene;

/// <summary>Per-workflow retention overrides.</summary>
internal sealed class HygieneService(FbmcpDbContext db, TimeProvider time)
{
    public async Task<IReadOnlyList<WorkflowRetentionPolicy>> ListRetentionAsync(CancellationToken ct) =>
        await db.WorkflowRetentionPolicies.AsNoTracking().OrderBy(r => r.WorkflowId).ToListAsync(ct);

    public async Task<WorkflowRetentionPolicy> SaveRetentionAsync(
        string workflowId, int runResultsDays, string by, CancellationToken ct)
    {
        WorkflowRetentionPolicy? row = await db.WorkflowRetentionPolicies.FirstOrDefaultAsync(r => r.WorkflowId == workflowId, ct);
        if (row is null)
        {
            row = new WorkflowRetentionPolicy { WorkflowId = workflowId };
            db.WorkflowRetentionPolicies.Add(row);
        }
        row.RunResultsDays = Math.Clamp(runResultsDays, 0, 3650);
        row.UpdatedBy = by;
        row.UpdatedAt = time.GetUtcNow();
        await db.SaveChangesAsync(ct);
        return row;
    }

    public async Task<bool> DeleteRetentionAsync(string workflowId, CancellationToken ct)
    {
        WorkflowRetentionPolicy? row = await db.WorkflowRetentionPolicies.FirstOrDefaultAsync(r => r.WorkflowId == workflowId, ct);
        if (row is null) return false;
        db.WorkflowRetentionPolicies.Remove(row);
        await db.SaveChangesAsync(ct);
        return true;
    }
}
