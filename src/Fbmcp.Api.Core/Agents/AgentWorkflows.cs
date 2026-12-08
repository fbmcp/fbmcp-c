// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.Core.Agents;

/// <summary>
/// The workflows an agent may touch: the ones it registered (docs/features/auth.md). Config reads, claims and ingest
/// for any other workflow are refused, so one agent's token cannot read or change another workflow's data.
/// </summary>
internal static class AgentWorkflows
{
    /// <summary>True when the agent exists, is enabled and registered <paramref name="workflowId"/>.</summary>
    public static Task<bool> ServesAsync(FbmcpDbContext db, string agentId, string workflowId, CancellationToken ct) =>
        db.Agents.AnyAsync(a => a.Id == agentId && !a.Disabled && a.Workflows.Contains(workflowId), ct);
}
