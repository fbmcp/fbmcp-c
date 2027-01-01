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
using Fbmcp.Auth.Database;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

using Fbmcp.Api.Core.Licensing;
using Fbmcp.Api.Licensing;

namespace Fbmcp.Api.Agents;

/// <summary>
/// The calls fbmcp-w makes, on the contract's exact paths. They answer
/// only with the codes the contract names, plus 400 for a malformed request and 403 for the wrong agent.
/// Agents only read workflow configs, and only for the workflows they registered: configs are stored through the
/// operator API (daph, fbmcp-admin), never with an agent token.
/// </summary>
internal static class AgentEndpoints
{
    public const string Group = "agent";

    /// <summary>The state of the agent's workflows and configs, with every answer to a poll.</summary>
    public const string ConfigsHeader = "X-Fbmcp-Configs";

    public static void Map(IEndpointRouteBuilder app)
    {
        RouteGroupBuilder g = app.MapGroup("").WithGroupName(Group).RequireAuthorization(Policies.Agent).WorksAcrossUsers().WithTags("Agent contract")
            .WithMetadata(new RequiresLicense(StatusCodes.Status403Forbidden, LicenseProducts.FbmcpC))
            .WithMetadata(new ProducesResponseTypeAttribute(StatusCodes.Status401Unauthorized), new ProducesResponseTypeAttribute(StatusCodes.Status403Forbidden));

        g.MapGet("/workflows/{workflowId}/config", GetConfig).WithName("getWorkflowConfig");
        g.MapGet("/workflows/{workflowId}/config/{revision:long}", GetConfigRevision).WithName("getWorkflowConfigRevision");
        g.MapPost("/agents/{agentId}/register", Register).WithName("registerAgent");
        g.MapGet("/agents/{agentId}/workflows", GetAgentWorkflows).WithName("getAgentWorkflows");
        g.MapGet("/agents/{agentId}/work", PollWork).WithName("pollWork");
        g.MapPost("/work/{workId}/claim", Claim).WithName("claimWork");
        g.MapPost("/work/{workId}/lease", Renew).WithName("renewLease");
        g.MapPost("/runs/{runId}/events", PostRunEvents).WithName("postRunEvents");
        g.MapPost("/audit/batches", PostAuditBatch).WithName("postAuditBatch");
        g.MapPost("/workflows/{workflowId}/source/lease", TakeSourceLease).WithName("takeSourceLease");
        g.MapDelete("/workflows/{workflowId}/source/lease", ReleaseSourceLease).WithName("releaseSourceLease");
        g.MapPut("/workflows/{workflowId}/source/cursor", SaveSourceCursor).WithName("saveSourceCursor")
            .Produces(StatusCodes.Status412PreconditionFailed);
    }

    /// <summary>A run of a source workflow takes the read lease before it reads, and gets the cursor to start after.</summary>
    private static async Task<Results<Ok<SourceLeaseDocument>, Conflict<ProblemDetails>, BadRequest<ProblemDetails>, StatusCodeHttpResult>> TakeSourceLease(
        string workflowId, [FromBody] SourceLeaseRequest body, ClaimsPrincipal user, SourceCursors sources,
        Microsoft.Extensions.Options.IOptions<SourcesOptions> options, CancellationToken ct)
    {
        SourceResult r = await sources.TakeLeaseAsync(AgentClaims.AgentOf(user), workflowId, body.RunId, ct);
        return r.Outcome switch
        {
            SourceOutcome.Ok => TypedResults.Ok(new SourceLeaseDocument
            {
                RunId = r.State!.LeaseRunId!,
                LeaseSeconds = Math.Max(30, options.Value.LeaseSeconds),
                ExpiresAt = r.State.LeaseUntil!.Value,
                Cursor = r.State is { Fingerprint: { } f, Cursor: { } c } ? new SourceCursorDocument
                {
                    Fingerprint = f,
                    Cursor = c,
                    RunId = r.State.CursorRunId,
                    SavedAt = r.State.SavedAt,
                } : null,
            }),
            SourceOutcome.Conflict => TypedResults.Conflict(new ProblemDetails { Title = "busy", Detail = r.Error, Status = 409 }),
            SourceOutcome.Forbidden => Forbidden(),
            _ => TypedResults.BadRequest(new ProblemDetails { Title = "invalid", Detail = r.Error, Status = 400 }),
        };
    }

    /// <summary>A run that stores no cursor (failed, cancelled) ends its lease, so the next read need not wait for it.</summary>
    private static async Task<Results<NoContent, BadRequest<ProblemDetails>, StatusCodeHttpResult>> ReleaseSourceLease(
        string workflowId, [FromQuery] string? runId, ClaimsPrincipal user, SourceCursors sources, CancellationToken ct)
    {
        SourceResult r = await sources.ReleaseAsync(AgentClaims.AgentOf(user), workflowId, runId, ct);
        return r.Outcome switch
        {
            SourceOutcome.Ok => TypedResults.NoContent(),
            SourceOutcome.Forbidden => Forbidden(),
            _ => TypedResults.BadRequest(new ProblemDetails { Title = "invalid", Detail = r.Error, Status = 400 }),
        };
    }

    /// <summary>A run that read the whole source stores its cursor once every row it sent is stored; that ends its lease.</summary>
    private static async Task<Results<NoContent, Conflict<ProblemDetails>, BadRequest<ProblemDetails>, StatusCodeHttpResult>> SaveSourceCursor(
        string workflowId, [FromBody] SourceCursorSave body, ClaimsPrincipal user, SourceCursors sources, CancellationToken ct)
    {
        SourceResult r = await sources.SaveAsync(AgentClaims.AgentOf(user), workflowId, body.RunId, body.Fingerprint, body.Cursor, body.Rows, ct);
        return r.Outcome switch
        {
            SourceOutcome.Ok => TypedResults.NoContent(),
            SourceOutcome.Conflict => TypedResults.Conflict(new ProblemDetails { Title = "rows not stored yet", Detail = r.Error, Status = 409 }),
            SourceOutcome.LeaseLost => TypedResults.StatusCode(StatusCodes.Status412PreconditionFailed),
            SourceOutcome.Forbidden => Forbidden(),
            _ => TypedResults.BadRequest(new ProblemDetails { Title = "invalid", Detail = r.Error, Status = 400 }),
        };
    }

    private static WorkflowConfigDocument ToDocument(ConfigDocument d) => new()
    {
        WorkflowId = d.WorkflowId,
        Revision = d.Revision,
        Config = d.Config,
        UpdatedAt = d.UpdatedAt,
        UpdatedBy = d.UpdatedBy,
    };

    private static async Task<Results<Ok<WorkflowConfigDocument>, NotFound, BadRequest, StatusCodeHttpResult>> GetConfig(
        string workflowId, ClaimsPrincipal user, ConfigService configs, FbmcpDbContext db, HttpContext http, CancellationToken ct)
    {
        if (!Ids.IsWorkflowId(workflowId))
        {
            return TypedResults.BadRequest();
        }
        if (!await AgentWorkflows.ServesAsync(db, AgentClaims.AgentOf(user), workflowId, ct))
        {
            return Forbidden();
        }
        if (await configs.GetLatestAsync(workflowId, ct) is not { } doc)
        {
            return TypedResults.NotFound();
        }
        http.Response.Headers.ETag = doc.ETag;
        return TypedResults.Ok(ToDocument(doc));
    }

    private static async Task<Results<Ok<WorkflowConfigDocument>, NotFound, BadRequest, StatusCodeHttpResult>> GetConfigRevision(
        string workflowId, long revision, ClaimsPrincipal user, ConfigService configs, FbmcpDbContext db, CancellationToken ct)
    {
        if (!Ids.IsWorkflowId(workflowId) || revision < 1)
        {
            return TypedResults.BadRequest();
        }
        if (!await AgentWorkflows.ServesAsync(db, AgentClaims.AgentOf(user), workflowId, ct))
        {
            return Forbidden();
        }
        return await configs.GetRevisionAsync(workflowId, revision, ct) is { } doc
            ? TypedResults.Ok(ToDocument(doc))
            : TypedResults.NotFound();
    }

    private static async Task<Results<NoContent, Conflict, BadRequest, StatusCodeHttpResult>> Register(
        string agentId, [FromBody] AgentRegistration body, ClaimsPrincipal user, AgentRegistry agents, CancellationToken ct)
    {
        if (agentId != AgentClaims.AgentOf(user) || (body.AgentId is not null && body.AgentId != agentId))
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

    private static async Task<Results<Ok<AgentWorkflowList>, StatusCodeHttpResult>> GetAgentWorkflows(
        string agentId, ClaimsPrincipal user, WorkService work, CancellationToken ct)
    {
        if (agentId != AgentClaims.AgentOf(user))
        {
            return Forbidden();
        }
        return await work.ConfigsAsync(agentId, ct) is { } configs
            ? TypedResults.Ok(new AgentWorkflowList { Workflows = [.. configs.Revisions.Keys], Revisions = configs.Revisions, State = configs.State })
            : Forbidden();
    }

    private static async Task<Results<Ok<WorkItemDocument>, NoContent, BadRequest, StatusCodeHttpResult>> PollWork(
        string agentId, int? wait, string? configs, ClaimsPrincipal user, AgentRegistry agents, WorkService work, HttpContext http, CancellationToken ct)
    {
        if (agentId != AgentClaims.AgentOf(user))
        {
            return Forbidden();
        }
        int seconds = wait ?? 30;
        if (seconds is < 0 or > 60)
        {
            return TypedResults.BadRequest();
        }
        await agents.TouchAsync(agentId, ct);
        WorkPoll poll;
        try
        {
            poll = await work.PollAsync(agentId, TimeSpan.FromSeconds(seconds), configs, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return TypedResults.NoContent(); // The agent hung up.
        }
        http.Response.Headers[ConfigsHeader] = poll.Configs ?? "";
        if (poll.Item is not { } item)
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
        string agent = AgentClaims.AgentOf(user);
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
        string agent = AgentClaims.AgentOf(user);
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
        string agent = AgentClaims.AgentOf(user);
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
        string agent = AgentClaims.AgentOf(user);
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
