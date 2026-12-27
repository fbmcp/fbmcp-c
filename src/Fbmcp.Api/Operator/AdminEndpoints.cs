// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using System.Text.Json.Nodes;
using Fbmcp.Api.Auth;
using Fbmcp.Auth;
using Fbmcp.Api.Core;
using Fbmcp.Api.Core.Agents;
using Fbmcp.Api.Core.Audit;
using Fbmcp.Api.Core.Portal;
using Fbmcp.Api.Data;
using Fbmcp.Api.Hosting;
using Fbmcp.Api.Licensing;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Fbmcp.Api.Operator;

/// <summary>The signed-in user, agents, tokens, audit copies and portal activity (docs/features/operator-api.md).</summary>
internal static class AdminEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        RouteGroupBuilder agents = api.MapGroup("/agents").WithTags("Agents");
        agents.MapGet("", ListAgents).WithName("listAgents").RequireAuthorization(Policies.Viewer);
        agents.MapGet("/{agentId}", GetAgent).WithName("getAgent").RequireAuthorization(Policies.Viewer);
        agents.MapPost("", CreateAgent).WithName("createAgent").RequireAuthorization(Policies.Admin);
        agents.MapPost("/{agentId}/disable", (string agentId, ClaimsPrincipal p, AgentRegistry r, PortalActionLog l, CancellationToken ct) =>
            SetDisabled(agentId, true, p, r, l, ct)).WithName("disableAgent").RequireAuthorization(Policies.Admin);
        agents.MapPost("/{agentId}/enable", (string agentId, ClaimsPrincipal p, AgentRegistry r, PortalActionLog l, CancellationToken ct) =>
            SetDisabled(agentId, false, p, r, l, ct)).WithName("enableAgent").RequireAuthorization(Policies.Admin);
        agents.MapPut("/{agentId}/workflows", SetAgentWorkflows).WithName("setAgentWorkflows").RequireAuthorization(Policies.Operator);

        agents.MapGet("/{agentId}/credentials", ListCredentials).WithName("listCredentials").WithTags("Credentials").RequireAuthorization(Policies.Admin);
        agents.MapPost("/{agentId}/credentials", CreateCredential).WithName("createCredential").WithTags("Credentials").RequireAuthorization(Policies.Admin);
        api.MapPost("/credentials/{credentialId:guid}/revoke", RevokeCredential).WithName("revokeCredential").WithTags("Credentials").RequireAuthorization(Policies.Admin);

        RouteGroupBuilder audit = api.MapGroup("/audit").WithTags("Audit");
        audit.MapGet("/chains", Chains).WithName("listAuditChains").RequireAuthorization(Policies.Viewer);
        audit.MapGet("/{agentId}/entries", Entries).WithName("listAuditEntries").RequireAuthorization(Policies.Viewer);
        audit.MapPost("/{agentId}/resolve", Resolve).WithName("resolveAuditChain").RequireAuthorization(Policies.Admin);

        api.MapGet("/activity", Activity).WithName("listActivity").WithTags("Activity").RequireAuthorization(Policies.Viewer);
    }

    private static AgentDto ToDto(Agent a, AgentRegistry registry) => new(
        a.Id, a.DisplayName, registry.IsOnline(a), a.Disabled, a.Host, a.FbmcpVersion,
        a.NativeVersions is null ? null : JsonNode.Parse(a.NativeVersions) as JsonObject, a.Workflows, a.MaxConcurrentRuns,
        a.RegisteredAt, a.LastSeenAt, a.CreatedAt,
        a.Licenses is null ? null : JsonNode.Parse(a.Licenses) as JsonObject);

    private static async Task<Ok<IReadOnlyList<AgentDto>>> ListAgents(
        ClaimsPrincipal p, IOptions<AccessOptions> access, FbmcpDbContext db, AgentRegistry registry, CancellationToken ct) =>
        TypedResults.Ok<IReadOnlyList<AgentDto>>((await db.Agents.AsNoTracking().OrderBy(a => a.Id).ToListAsync(ct))
            .Select(a => Shown(ToDto(a, registry), access.Value.HidesStaff(p))).ToList());

    /// <summary>With <paramref name="hideStaff"/>, without the machine it runs on.</summary>
    private static AgentDto Shown(AgentDto a, bool hideStaff) =>
        hideStaff ? a with { Host = null, FbmcpVersion = null, Native = null, Licenses = null } : a;

    private static async Task<Results<Ok<AgentDto>, NotFound>> GetAgent(
        string agentId, ClaimsPrincipal p, IOptions<AccessOptions> access, FbmcpDbContext db, AgentRegistry registry, CancellationToken ct) =>
        await db.Agents.AsNoTracking().FirstOrDefaultAsync(a => a.Id == agentId, ct) is { } a
            ? TypedResults.Ok(Shown(ToDto(a, registry), access.Value.HidesStaff(p))) : TypedResults.NotFound();

    private static async Task<Results<Created<AgentDto>, ValidationProblem, Conflict>> CreateAgent(
        [FromBody] CreateAgentRequest body, ClaimsPrincipal p, AgentRegistry registry, PortalActionLog log, CancellationToken ct)
    {
        if (!Ids.IsAgentId(body.Id))
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["id"] = ["1-128 letters, digits, '.', '_', '-' (the agent's instanceId)"] });
        }
        PortalUser user = PortalUserClaims.Of(p);
        if (await registry.CreateAsync(body.Id, body.DisplayName, user.Name, ct) is not { } agent)
        {
            return TypedResults.Conflict();
        }
        await log.RecordAsync(user, "agent.created", "agent", agent.Id, null, ct);
        return TypedResults.Created($"/api/v1/agents/{Uri.EscapeDataString(agent.Id)}", ToDto(agent, registry));
    }

    private static async Task<Results<NoContent, NotFound>> SetDisabled(
        string agentId, bool disabled, ClaimsPrincipal p, AgentRegistry registry, PortalActionLog log, CancellationToken ct)
    {
        if (!await registry.SetDisabledAsync(agentId, disabled, ct))
        {
            return TypedResults.NotFound();
        }
        await log.RecordAsync(PortalUserClaims.Of(p), disabled ? "agent.disabled" : "agent.enabled", "agent", agentId, null, ct);
        return TypedResults.NoContent();
    }

    private static async Task<Results<Ok<AgentDto>, NotFound, ValidationProblem>> SetAgentWorkflows(
        string agentId, [FromBody] SetAgentWorkflowsRequest body, ClaimsPrincipal p, FbmcpDbContext db, AgentRegistry registry, PortalActionLog log, CancellationToken ct)
    {
        if (body.Workflows is null)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["workflows"] = ["workflows array is required"] });
        }
        string[] distinct = [.. body.Workflows.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        string[] invalid = [.. distinct.Where(w => !Ids.IsWorkflowId(w))];
        if (invalid.Length > 0)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["workflows"] = [$"Invalid workflow id(s): {string.Join(", ", invalid)}"] });
        }
        if (distinct.Length > 0)
        {
            HashSet<string> existing = [.. await db.Workflows.AsNoTracking().Where(w => distinct.Contains(w.Id)).Select(w => w.Id).ToListAsync(ct)];
            string[] missing = [.. distinct.Where(w => !existing.Contains(w))];
            if (missing.Length > 0)
            {
                return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["workflows"] = [$"Unknown workflow id(s): {string.Join(", ", missing)}"] });
            }
        }
        if (await registry.SetWorkflowsAsync(agentId, distinct, ct) is not { } agent)
        {
            return TypedResults.NotFound();
        }
        await log.RecordAsync(PortalUserClaims.Of(p), "agent.workflows.updated", "agent", agentId,
            new JsonObject { ["workflows"] = new JsonArray([.. agent.Workflows.Select(w => (JsonNode?)w)]) }, ct);
        return TypedResults.Ok(ToDto(agent, registry));
    }

    private static async Task<Ok<IReadOnlyList<CredentialDto>>> ListCredentials(string agentId, FbmcpDbContext db, CancellationToken ct) =>
        TypedResults.Ok<IReadOnlyList<CredentialDto>>((await db.AgentCredentials.AsNoTracking()
            .Where(c => c.AgentId == agentId).OrderByDescending(c => c.CreatedAt).ToListAsync(ct)).Select(CredentialDto.From).ToList());

    private static async Task<Results<Created<CreatedCredentialDto>, NotFound, ValidationProblem>> CreateCredential(
        string agentId, [FromBody] CreateCredentialRequest body, ClaimsPrincipal p, CredentialService credentials, PortalActionLog log, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(body.Name) || body.Name.Length > 128)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["name"] = ["1-128 characters"] });
        }
        // Agent tokens always expire: 90 days by default, a year at most (docs/features/auth.md).
        DateTimeOffset now = DateTimeOffset.UtcNow;
        DateTimeOffset expiresAt = body.ExpiresAt ?? now + CredentialService.DefaultLifetime;
        if (expiresAt <= now || expiresAt > now + CredentialService.MaxLifetime)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                ["expiresAt"] = [$"must be in the future and at most {CredentialService.MaxLifetime.TotalDays:0} days away"],
            });
        }
        PortalUser user = PortalUserClaims.Of(p);
        if (await credentials.CreateAsync(agentId, body.Name, expiresAt, user.Name, ct) is not { } created)
        {
            return TypedResults.NotFound();
        }
        await log.RecordAsync(user, "credential.created", "credential", created.Credential.Id.ToString(),
            new JsonObject { ["agentId"] = agentId, ["name"] = body.Name, ["prefix"] = created.Credential.TokenPrefix }, ct);
        return TypedResults.Created($"/api/v1/agents/{Uri.EscapeDataString(agentId)}/credentials",
            new CreatedCredentialDto(CredentialDto.From(created.Credential), created.Token));
    }

    private static async Task<Results<NoContent, NotFound>> RevokeCredential(
        Guid credentialId, ClaimsPrincipal p, CredentialService credentials, PortalActionLog log, CancellationToken ct)
    {
        if (!await credentials.RevokeAsync(credentialId, ct))
        {
            return TypedResults.NotFound();
        }
        await log.RecordAsync(PortalUserClaims.Of(p), "credential.revoked", "credential", credentialId.ToString(), null, ct);
        return TypedResults.NoContent();
    }

    private static async Task<Ok<IReadOnlyList<AuditChainDto>>> Chains(FbmcpDbContext db, CancellationToken ct) =>
        TypedResults.Ok<IReadOnlyList<AuditChainDto>>((await db.AuditChains.AsNoTracking().OrderBy(c => c.AgentId).ToListAsync(ct))
            .Select(AuditChainDto.From).ToList());

    private static async Task<Ok<PageOf<AuditEntryDto>>> Entries(string agentId, [AsParameters] AuditQuery q, FbmcpDbContext db, CancellationToken ct)
    {
        IQueryable<AuditEntryCopy> query = db.AuditEntries.AsNoTracking().Where(a => a.AgentId == agentId);
        if (q.RunId is not null) query = query.Where(a => a.RunId == q.RunId);
        if (q.Type is not null) query = query.Where(a => a.Type == q.Type);
        if (q.From is not null) query = query.Where(a => a.Time >= q.From);
        if (q.To is not null) query = query.Where(a => a.Time < q.To);
        int total = await query.CountAsync(ct);
        List<AuditEntryCopy> items = await query.OrderBy(a => a.Seq).Skip((q.P - 1) * q.Size).Take(q.Size).ToListAsync(ct);
        return TypedResults.Ok(new PageOf<AuditEntryDto>(items.Select(AuditEntryDto.From).ToList(), q.P, q.Size, total));
    }

    private static async Task<Results<NoContent, NotFound>> Resolve(
        string agentId, ClaimsPrincipal p, AuditChainService audit, PortalActionLog log, FbmcpDbContext db, CancellationToken ct)
    {
        AuditChain? before = await db.AuditChains.AsNoTracking().FirstOrDefaultAsync(c => c.AgentId == agentId, ct);
        if (before?.BrokenAtSeq is null || !await audit.ResolveAsync(agentId, ct))
        {
            return TypedResults.NotFound();
        }
        await log.RecordAsync(PortalUserClaims.Of(p), "audit.chain.resolved", "agent", agentId,
            new JsonObject { ["brokenAtSeq"] = before.BrokenAtSeq, ["reason"] = before.BrokenReason }, ct);
        return TypedResults.NoContent();
    }

    private static async Task<Ok<PageOf<PortalActionDto>>> Activity([AsParameters] ActivityQuery q, FbmcpDbContext db, CancellationToken ct)
    {
        IQueryable<PortalAction> query = db.PortalActions.AsNoTracking();
        if (q.TargetType is not null) query = query.Where(a => a.TargetType == q.TargetType);
        if (q.TargetId is not null) query = query.Where(a => a.TargetId == q.TargetId);
        int total = await query.CountAsync(ct);
        List<PortalAction> items = await query.OrderByDescending(a => a.Id).Skip((q.P - 1) * q.Size).Take(q.Size).ToListAsync(ct);
        return TypedResults.Ok(new PageOf<PortalActionDto>(items.Select(PortalActionDto.From).ToList(), q.P, q.Size, total));
    }
}
