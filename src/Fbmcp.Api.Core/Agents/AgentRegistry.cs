// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Fbmcp.Api.Core.Agents;

internal sealed record Registration(
    string AgentId, string? SessionId, string? Host, string? FbmcpVersion, string? NativeVersionsJson,
    IReadOnlyList<string> Workflows, int? MaxConcurrentRuns, string? LicensesJson = null);

internal enum RegisterOutcome
{
    Registered,

    /// <summary>Another session of this agent id is still active: two instances share one id (409).</summary>
    Duplicate,

    UnknownAgent,
}

/// <summary>Agents: register with the session rule, last-seen times, and the admin side (docs/features/auth.md).</summary>
internal sealed class AgentRegistry(FbmcpDbContext db, TimeProvider time, IOptions<AgentsOptions> options)
{
    public TimeSpan ActivityWindow => TimeSpan.FromSeconds(options.Value.ActivityWindowSeconds);

    public async Task<RegisterOutcome> RegisterAsync(Registration r, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(r);
        DateTimeOffset now = time.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        Agent? agent = (await db.Agents.FromSql($"SELECT * FROM agents WHERE id = {r.AgentId} FOR UPDATE").ToListAsync(ct)).FirstOrDefault();
        if (agent is null)
        {
            return RegisterOutcome.UnknownAgent;
        }
        string session = r.SessionId ?? "";
        if (agent.SessionId is not null && agent.SessionId != session
            && agent.LastSeenAt is { } seen && now - seen < ActivityWindow)
        {
            return RegisterOutcome.Duplicate;
        }
        agent.SessionId = session;
        agent.Host = r.Host;
        agent.FbmcpVersion = r.FbmcpVersion;
        agent.NativeVersions = r.NativeVersionsJson;
        agent.Licenses = r.LicensesJson;
        if (agent.Workflows.Count == 0 && r.Workflows.Count > 0)
        {
            agent.Workflows = [.. r.Workflows.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        }
        agent.MaxConcurrentRuns = r.MaxConcurrentRuns;
        agent.RegisteredAt = now;
        agent.LastSeenAt = now;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return RegisterOutcome.Registered;
    }

    /// <summary>Records that the agent called (poll, claim, renew).</summary>
    public Task TouchAsync(string agentId, CancellationToken ct)
    {
        DateTimeOffset now = time.GetUtcNow();
        return db.Agents.Where(a => a.Id == agentId).ExecuteUpdateAsync(s => s.SetProperty(a => a.LastSeenAt, now), ct);
    }

    public bool IsOnline(Agent agent)
    {
        ArgumentNullException.ThrowIfNull(agent);
        return agent.LastSeenAt is { } seen && time.GetUtcNow() - seen < ActivityWindow;
    }

    public async Task<Agent?> CreateAsync(string id, string? displayName, string createdBy, CancellationToken ct)
    {
        if (await db.Agents.AnyAsync(a => a.Id == id, ct))
        {
            return null;
        }
        var agent = new Agent { Id = id, DisplayName = displayName, CreatedAt = time.GetUtcNow(), CreatedBy = createdBy };
        db.Agents.Add(agent);
        await db.SaveChangesAsync(ct);
        return agent;
    }

    public async Task<bool> SetDisabledAsync(string id, bool disabled, CancellationToken ct)
    {
        bool updated = await db.Agents.Where(a => a.Id == id).ExecuteUpdateAsync(s => s.SetProperty(a => a.Disabled, disabled), ct) > 0;
        if (updated)
        {
            CredentialService.EvictAgent(id);
        }
        return updated;
    }

    public async Task<Agent?> SetWorkflowsAsync(string id, IReadOnlyList<string> workflows, CancellationToken ct)
    {
        Agent? agent = await db.Agents.FirstOrDefaultAsync(a => a.Id == id, ct).ConfigureAwait(false);
        if (agent is null)
        {
            return null;
        }
        agent.Workflows = [.. workflows.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return agent;
    }
}
