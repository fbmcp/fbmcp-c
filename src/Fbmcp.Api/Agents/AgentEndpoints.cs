// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using System.Text.Json;
using Fbmcp.Api.Auth;
using Fbmcp.Api.Core;
using Fbmcp.Api.Core.Agents;
using Fbmcp.Api.Core.Audit;
using Fbmcp.Api.Core.Configs;
using Fbmcp.Api.Core.Runs;
using Fbmcp.Api.Core.Work;
using Fbmcp.Api.Data;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

using Fbmcp.Api.Core.Licensing;
using Fbmcp.Api.Licensing;

namespace Fbmcp.Api.Agents;

/// <summary>
/// The nine calls fbmcp-w makes (docs/features/agent-api.md), on the contract's exact paths. They answer
/// only with the codes the contract names, plus 400 for a malformed request and 403 for the wrong agent.
/// </summary>
internal static class AgentEndpoints
{
    public const string Group = "agent";

    public static void Map(IEndpointRouteBuilder app)
    {
        RouteGroupBuilder g = app.MapGroup("").WithGroupName(Group).RequireAuthorization(Policies.Agent).WithTags("Agent contract")
            .WithMetadata(new RequiresLicense(StatusCodes.Status403Forbidden, LicenseProducts.FbmcpC))
            .WithMetadata(new ProducesResponseTypeAttribute(StatusCodes.Status401Unauthorized), new ProducesResponseTypeAttribute(StatusCodes.Status403Forbidden));

        g.MapGet("/workflows/{workflowId}/config", GetConfig).WithName("getWorkflowConfig");
        g.MapPut("/workflows/{workflowId}/config", PutConfig).WithName("putWorkflowConfig").Produces(StatusCodes.Status412PreconditionFailed);
        g.MapGet("/workflows/{workflowId}/config/{revision:long}", GetConfigRevision).WithName("getWorkflowConfigRevision");
        g.MapPost("/agents/{agentId}/register", Register).WithName("registerAgent");
        g.MapGet("/agents/{agentId}/work", PollWork).WithName("pollWork");
        g.MapPost("/work/{workId}/claim", Claim).WithName("claimWork");
        g.MapPost("/work/{workId}/lease", Renew).WithName("renewLease");
        g.MapPost("/runs/{runId}/events", PostRunEvents).WithName("postRunEvents");
        g.MapPost("/audit/batches", PostAuditBatch).WithName("postAuditBatch");
    }

    private static WorkflowConfigDocument ToDocument(ConfigDocument d) => new()
    {
        WorkflowId = d.WorkflowId,
        Revision = d.Revision,
        Config = d.Config,
        UpdatedAt = d.UpdatedAt,
        UpdatedBy = d.UpdatedBy,
    };

    private static async Task<Results<Ok<WorkflowConfigDocument>, NotFound, BadRequest>> GetConfig(
        string workflowId, ConfigService configs, HttpContext http, CancellationToken ct)
    {
        if (!Ids.IsWorkflowId(workflowId))
        {
            return TypedResults.BadRequest();
        }
        if (await configs.GetLatestAsync(workflowId, ct) is not { } doc)
        {
            return TypedResults.NotFound();
        }
        http.Response.Headers.ETag = doc.ETag;
        return TypedResults.Ok(ToDocument(doc));
    }

    private static async Task<Results<Ok<WorkflowConfigDocument>, NotFound, BadRequest>> GetConfigRevision(
        string workflowId, long revision, ConfigService configs, CancellationToken ct)
    {
        if (!Ids.IsWorkflowId(workflowId) || revision < 1)
        {
            return TypedResults.BadRequest();
        }
        return await configs.GetRevisionAsync(workflowId, revision, ct) is { } doc
            ? TypedResults.Ok(ToDocument(doc))
            : TypedResults.NotFound();
    }

    private static async Task<Results<Ok<WorkflowConfigDocument>, StatusCodeHttpResult, ValidationProblem, BadRequest>> PutConfig(
        string workflowId, [FromBody] PutWorkflowConfigRequest body, [FromHeader(Name = "If-Match")] string? ifMatch,
        [FromHeader(Name = "If-None-Match")] string? ifNoneMatch, ClaimsPrincipal user, ConfigService configs, HttpContext http, CancellationToken ct)
    {
        string agent = Claims.AgentOf(user);
        if (!Ids.IsWorkflowId(workflowId))
        {
            return TypedResults.BadRequest();
        }
        if (body.AgentId is not null && body.AgentId != agent)
        {
            return TypedResults.StatusCode(StatusCodes.Status403Forbidden);
        }
        PutCondition condition = ifNoneMatch?.Trim() == "*" ? PutCondition.CreateOnly
            : !string.IsNullOrWhiteSpace(ifMatch) ? PutCondition.IfMatch : PutCondition.None;
        // fbmcp-w already sends "agent:<id>" as its actor; never prefix it twice. agent_id records who pushed either way.
        string prefix = $"agent:{agent}";
        string actor = string.IsNullOrWhiteSpace(body.Actor) ? prefix
            : body.Actor.StartsWith(prefix, StringComparison.Ordinal) ? body.Actor : $"{prefix}/{body.Actor}";
        PutConfigResult r = await configs.PutAsync(new PutConfigCommand(
            workflowId, body.Config, condition, ifMatch, body.Hash, RevisionSources.Agent, agent, Truncate(actor, 256)!, null), ct);
        switch (r.Outcome)
        {
            case PutOutcome.Stored:
                http.Response.Headers.ETag = r.Document!.ETag;
                return TypedResults.Ok(ToDocument(r.Document));
            case PutOutcome.Invalid:
                return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["config"] = [.. r.Errors!] });
            default:
                return TypedResults.StatusCode(StatusCodes.Status412PreconditionFailed);
        }
    }

    private static async Task<Results<NoContent, Conflict, BadRequest, StatusCodeHttpResult>> Register(
        string agentId, [FromBody] AgentRegistration body, ClaimsPrincipal user, AgentRegistry agents, CancellationToken ct)
    {
        if (agentId != Claims.AgentOf(user) || (body.AgentId is not null && body.AgentId != agentId))
        {
            return Forbidden();
        }
        if (body.SessionId is { Length: > 128 } || body.Workflows?.Any(w => !Ids.IsWorkflowId(w)) == true)
        {
            return TypedResults.BadRequest();
        }
        string? native = body.Native is null ? null : JsonSerializer.Serialize(body.Native, JsonSerializerOptions.Web);
        string? licenses = body.Licenses is null ? null : JsonSerializer.Serialize(body.Licenses, JsonSerializerOptions.Web);
        RegisterOutcome outcome = await agents.RegisterAsync(new Registration(
            agentId, body.SessionId, Truncate(body.Host, 256), Truncate(body.FbmcpVersion, 64), native,
            body.Workflows ?? [], body.MaxConcurrentRuns, licenses), ct);
        return outcome switch
        {
            RegisterOutcome.Registered => TypedResults.NoContent(),
            RegisterOutcome.Duplicate => TypedResults.Conflict(),
            _ => Forbidden(),
        };
    }

    private static async Task<Results<Ok<WorkItemDocument>, NoContent, BadRequest, StatusCodeHttpResult>> PollWork(
        string agentId, int? wait, ClaimsPrincipal user, AgentRegistry agents, WorkService work, CancellationToken ct)
    {
        if (agentId != Claims.AgentOf(user))
        {
            return Forbidden();
        }
        int seconds = wait ?? 30;
        if (seconds is < 0 or > 60)
        {
            return TypedResults.BadRequest();
        }
        await agents.TouchAsync(agentId, ct);
        WorkItem? item;
        try
        {
            item = await work.PollAsync(agentId, TimeSpan.FromSeconds(seconds), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return TypedResults.NoContent(); // The agent hung up.
        }
        if (item is null)
        {
            return TypedResults.NoContent();
        }
        return TypedResults.Ok(new WorkItemDocument
        {
            WorkId = item.WorkId,
            WorkflowId = item.WorkflowId,
            Revision = item.Revision,
            Archives = item.Archives,
            Sets = item.Sets,
            RequestedBy = item.RequestedBy,
            RequestId = item.RequestId,
        });
    }

    private static async Task<Results<Ok<LeaseDocument>, Conflict, NotFound, BadRequest, StatusCodeHttpResult>> Claim(
        string workId, [FromBody] ClaimRequest body, ClaimsPrincipal user, AgentRegistry agents, WorkService work, CancellationToken ct)
    {
        string agent = Claims.AgentOf(user);
        if (body.AgentId != agent)
        {
            return Forbidden();
        }
        if (!Ids.IsWorkId(workId))
        {
            return TypedResults.BadRequest();
        }
        await agents.TouchAsync(agent, ct);
        return Lease(await work.ClaimAsync(workId, agent, ct));
    }

    private static async Task<Results<Ok<LeaseDocument>, Conflict, NotFound, BadRequest, StatusCodeHttpResult>> Renew(
        string workId, [FromBody] RenewRequest body, ClaimsPrincipal user, AgentRegistry agents, WorkService work, CancellationToken ct)
    {
        string agent = Claims.AgentOf(user);
        if (body.AgentId != agent)
        {
            return Forbidden();
        }
        if (!Ids.IsWorkId(workId) || string.IsNullOrEmpty(body.LeaseId))
        {
            return TypedResults.BadRequest();
        }
        await agents.TouchAsync(agent, ct);
        return Lease(await work.RenewAsync(workId, agent, body.LeaseId, ct));
    }

    private static Results<Ok<LeaseDocument>, Conflict, NotFound, BadRequest, StatusCodeHttpResult> Lease(LeaseResult r) => r.Outcome switch
    {
        LeaseOutcome.Granted => TypedResults.Ok(new LeaseDocument
        {
            LeaseId = r.Lease!.LeaseId,
            LeaseSeconds = r.Lease.LeaseSeconds,
            ExpiresAt = r.Lease.ExpiresAt,
            CancelRequested = r.Lease.CancelRequested,
        }),
        LeaseOutcome.Conflict => TypedResults.Conflict(),
        _ => TypedResults.NotFound(),
    };

    private static async Task<Results<NoContent, NotFound, BadRequest, StatusCodeHttpResult>> PostRunEvents(
        string runId, [FromBody] RunEventBatch body, ClaimsPrincipal user, RunService runs, CancellationToken ct)
    {
        string agent = Claims.AgentOf(user);
        if (body.AgentId != agent)
        {
            return Forbidden();
        }
        if (!Ids.IsUlid(runId) || !Ids.IsWorkId(body.WorkId) || body.Events is null
            || body.Events.Any(e => e.Seq < 1 || string.IsNullOrEmpty(e.Type) || e.Type.Length > 64 || e.Data is null))
        {
            return TypedResults.BadRequest();
        }
        EventsOutcome outcome = await runs.PostEventsAsync(runId, agent, body.WorkId!,
            body.Events.Select(e => new IncomingEvent(e.Seq, e.Type!, e.Time, e.Data!)).ToList(), ct);
        return outcome switch
        {
            EventsOutcome.Accepted => TypedResults.NoContent(),
            EventsOutcome.NotFound => TypedResults.NotFound(),
            _ => Forbidden(),
        };
    }

    private static async Task<Results<Ok<AuditBatchResult>, BadRequest, StatusCodeHttpResult>> PostAuditBatch(
        [FromBody] AuditBatch body, ClaimsPrincipal user, AuditChainService audit, CancellationToken ct)
    {
        string agent = Claims.AgentOf(user);
        if (body.AgentId != agent)
        {
            return Forbidden();
        }
        if (body.Entries is null)
        {
            return TypedResults.BadRequest();
        }
        long accepted = await audit.AcceptAsync(agent, body.Entries, ct);
        return TypedResults.Ok(new AuditBatchResult { AcceptedThroughSeq = accepted });
    }

    private static string? Truncate(string? s, int max) => s is null || s.Length <= max ? s : s[..max];

    /// <summary>403. Not Forbid(): there is no default scheme to challenge with.</summary>
    internal static StatusCodeHttpResult Forbidden() => TypedResults.StatusCode(StatusCodes.Status403Forbidden);
}
