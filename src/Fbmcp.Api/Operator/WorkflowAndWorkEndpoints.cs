// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using System.Text.Json.Nodes;
using Fbmcp.Api.Auth;
using Fbmcp.Api.Core;
using Fbmcp.Api.Core.Configs;
using Fbmcp.Api.Core.Portal;
using Fbmcp.Api.Core.Work;
using Fbmcp.Api.Data;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.Operator;

/// <summary>Workflows and work for the portal (docs/features/operator-api.md).</summary>
internal static class WorkflowAndWorkEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        RouteGroupBuilder wf = api.MapGroup("/workflows").WithTags("Workflows");
        wf.MapGet("", ListWorkflows).WithName("listWorkflows").RequireAuthorization(Policies.Viewer);
        wf.MapGet("/{workflowId}", GetLatest).WithName("getWorkflow").RequireAuthorization(Policies.Viewer);
        wf.MapGet("/{workflowId}/revisions", History).WithName("listWorkflowRevisions").RequireAuthorization(Policies.Viewer);
        wf.MapGet("/{workflowId}/revisions/{revision:long}", GetRevision).WithName("getWorkflowRevision").RequireAuthorization(Policies.Viewer);
        wf.MapGet("/{workflowId}/diff", Diff).WithName("diffWorkflowRevisions").RequireAuthorization(Policies.Viewer);
        wf.MapPut("/{workflowId}/config", Store).WithName("storeWorkflowConfig").Produces(StatusCodes.Status412PreconditionFailed).RequireAuthorization(Policies.Operator);

        wf.MapPut("/{workflowId}/thresholds", StoreThresholds).WithName("storeWorkflowThresholds").RequireAuthorization(Policies.Operator);

        RouteGroupBuilder work = api.MapGroup("/work").WithTags("Work");
        work.MapPost("", CreateWork).WithName("createWork").RequireAuthorization(Policies.Operator);
        work.MapGet("", ListWork).WithName("listWork").RequireAuthorization(Policies.Viewer);
        work.MapGet("/{workId}", GetWork).WithName("getWork").RequireAuthorization(Policies.Viewer);
        work.MapPost("/{workId}/cancel", CancelWork).WithName("cancelWork").RequireAuthorization(Policies.Operator);
        work.MapPost("/{workId}/retry", RetryWork).WithName("retryWork").RequireAuthorization(Policies.Operator);
    }

    private static async Task<Ok<PageOf<WorkflowDto>>> ListWorkflows(
        [AsParameters] PageQuery q, ConfigService configs, Datasets datasets, CancellationToken ct)
    {
        (IReadOnlyList<Workflow> items, int total) = await configs.ListAsync(q.P, q.Size, ct);
        string[] ids = [.. items.Select(w => w.Id)];
        Dictionary<string, JsonObject?> sets = await datasets.OfAsync(ids, ct);
        Dictionary<string, CommittedSnapshot> snapshots = await datasets.CommittedAsync(ids, ct);
        return TypedResults.Ok(new PageOf<WorkflowDto>(
            [.. items.Select(w => WorkflowDto.From(w, sets.GetValueOrDefault(w.Id), snapshots.GetValueOrDefault(w.Id)))], q.P, q.Size, total));
    }

    private static async Task<Results<Ok<RevisionDto>, NotFound>> GetLatest(string workflowId, ConfigService configs, HttpContext http, CancellationToken ct)
    {
        if (await configs.GetLatestAsync(workflowId, ct) is not { } d)
        {
            return TypedResults.NotFound();
        }
        http.Response.Headers.ETag = d.ETag;
        return TypedResults.Ok(RevisionDto.From(d));
    }

    private static async Task<Ok<IReadOnlyList<RevisionDto>>> History(string workflowId, ConfigService configs, CancellationToken ct) =>
        TypedResults.Ok<IReadOnlyList<RevisionDto>>((await configs.HistoryAsync(workflowId, ct)).Select(RevisionDto.From).ToList());

    private static async Task<Results<Ok<RevisionDto>, NotFound>> GetRevision(string workflowId, long revision, ConfigService configs, CancellationToken ct) =>
        await configs.GetRevisionAsync(workflowId, revision, ct) is { } d ? TypedResults.Ok(RevisionDto.From(d)) : TypedResults.NotFound();

    private static async Task<Results<Ok<IReadOnlyList<ConfigChange>>, NotFound>> Diff(
        string workflowId, long from, long to, ConfigService configs, CancellationToken ct)
    {
        if (await configs.GetRevisionAsync(workflowId, from, ct) is not { } a || await configs.GetRevisionAsync(workflowId, to, ct) is not { } b)
        {
            return TypedResults.NotFound();
        }
        var changes = new List<ConfigChange>();
        JsonDiff.Compare("", a.Config, b.Config, changes);
        return TypedResults.Ok<IReadOnlyList<ConfigChange>>(changes);
    }

    /// <summary>Same rules as the agent's PUT: If-Match with the ETag, or If-None-Match: * for the first revision.</summary>
    private static async Task<Results<Ok<RevisionDto>, StatusCodeHttpResult, ValidationProblem, BadRequest>> Store(
        string workflowId, [FromBody] StoreConfigRequest body, [FromHeader(Name = "If-Match")] string? ifMatch,
        [FromHeader(Name = "If-None-Match")] string? ifNoneMatch, ClaimsPrincipal principal, ConfigService configs,
        PortalActionLog log, HttpContext http, CancellationToken ct)
    {
        if (!Ids.IsWorkflowId(workflowId))
        {
            return TypedResults.BadRequest();
        }
        PortalUser user = KeycloakSetup.User(principal);
        PutCondition condition = ifNoneMatch?.Trim() == "*" ? PutCondition.CreateOnly
            : !string.IsNullOrWhiteSpace(ifMatch) ? PutCondition.IfMatch : PutCondition.None;
        PutConfigResult r = await configs.PutAsync(new PutConfigCommand(
            workflowId, body.Config, condition, ifMatch, null, RevisionSources.Portal, null, user.Name, user.Id), ct);
        switch (r.Outcome)
        {
            case PutOutcome.Stored:
                await log.RecordAsync(user, "config.stored", "workflow", workflowId,
                    new JsonObject { ["revision"] = r.Document!.Revision }, ct);
                http.Response.Headers.ETag = r.Document.ETag;
                return TypedResults.Ok(RevisionDto.From(r.Document));
            case PutOutcome.Invalid:
                return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["config"] = [.. r.Errors!] });
            default:
                return TypedResults.StatusCode(StatusCodes.Status412PreconditionFailed);
        }
    }

    /// <summary>The thresholds the Overview may override per workflow, and the smallest value each accepts.</summary>
    private static readonly Dictionary<string, double> ThresholdMinimums = new(StringComparer.Ordinal)
    {
        ["eventsRatio"] = 1, ["eventsMinExtra"] = 0, ["terminalRatio"] = 1, ["terminalMinExtra"] = 0,
        ["failRatio"] = 1, ["failMin"] = 0, ["slowRatio"] = 1, ["slowMin"] = 0,
    };

    private static async Task<Results<Ok<WorkflowDto>, NotFound, ValidationProblem>> StoreThresholds(
        string workflowId, [FromBody] StoreThresholdsRequest body, ClaimsPrincipal principal, FbmcpDbContext db,
        PortalActionLog log, TimeProvider time, Datasets datasets, CancellationToken ct)
    {
        if (await db.Workflows.FirstOrDefaultAsync(w => w.Id == workflowId && w.LatestRevision > 0, ct) is not { } workflow)
        {
            return TypedResults.NotFound();
        }
        var errors = new Dictionary<string, string[]>();
        foreach ((string key, JsonNode? value) in body.Thresholds ?? [])
        {
            if (!ThresholdMinimums.TryGetValue(key, out double min)) errors[key] = ["not a threshold"];
            else if (value is not JsonValue v || !v.TryGetValue(out double n) || !double.IsFinite(n) || n < min) errors[key] = [$"a number of at least {min}"];
        }
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }
        workflow.Thresholds = body.Thresholds is { Count: > 0 } t ? t.ToJsonString() : null;
        workflow.UpdatedAt = time.GetUtcNow();
        await db.SaveChangesAsync(ct);
        PortalUser user = KeycloakSetup.User(principal);
        await log.RecordAsync(user, "thresholds.stored", "workflow", workflowId, new JsonObject { ["thresholds"] = body.Thresholds?.DeepClone() }, ct);
        return TypedResults.Ok(WorkflowDto.From(workflow, (await datasets.OfAsync([workflowId], ct)).GetValueOrDefault(workflowId),
            (await datasets.CommittedAsync([workflowId], ct)).GetValueOrDefault(workflowId)));
    }

    private static async Task<Results<Created<WorkItemDto>, Ok<WorkItemDto>, ValidationProblem>> CreateWork(
        [FromBody] CreateWorkRequest body, ClaimsPrincipal principal, WorkService work, PortalActionLog log, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        if (!Ids.IsWorkflowId(body.WorkflowId)) errors["workflowId"] = ["not a workflow id"];
        if (body.Archives is null || body.Archives.Count == 0 || body.Archives.Any(string.IsNullOrWhiteSpace)) errors["archives"] = ["at least one archive path"];
        if (body.Sets?.Any(s => !s.Contains('=', StringComparison.Ordinal)) == true) errors["sets"] = ["each set is path=value"];
        if (body.TargetAgentId is not null && !Ids.IsAgentId(body.TargetAgentId)) errors["targetAgentId"] = ["not an agent id"];
        if (body.WorkId is not null && !Ids.IsWorkId(body.WorkId)) errors["workId"] = ["1-128 characters"];
        if (body.RequestId is { Length: > 128 }) errors["requestId"] = ["at most 128 characters"];
        if (body.Revision is < 1) errors["revision"] = ["1 or more"];
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }
        PortalUser user = KeycloakSetup.User(principal);
        (CreateWorkOutcome outcome, WorkItem? item) = await work.CreateAsync(new CreateWork(
            body.WorkflowId, body.Revision, body.Archives!, body.Sets ?? [], body.TargetAgentId, body.RequestId, body.WorkId, user.Name, user.Id), ct);
        switch (outcome)
        {
            case CreateWorkOutcome.Created:
                await log.RecordAsync(user, "work.created", "work", item!.WorkId, new JsonObject
                {
                    ["workflowId"] = item.WorkflowId,
                    ["archives"] = new JsonArray(item.Archives.Select(a => (JsonNode?)a).ToArray()),
                    ["setNames"] = new JsonArray(item.Sets.Select(s => (JsonNode?)s.Split('=', 2)[0]).ToArray()),
                    ["targetAgentId"] = item.TargetAgentId,
                }, ct);
                return TypedResults.Created($"/api/v1/work/{Uri.EscapeDataString(item.WorkId)}", WorkItemDto.From(item));
            case CreateWorkOutcome.Existing:
                return TypedResults.Ok(WorkItemDto.From(item!));
            case CreateWorkOutcome.UnknownWorkflow:
                return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["workflowId"] = ["the workflow has no config yet"] });
            case CreateWorkOutcome.UnknownAgent:
                return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["targetAgentId"] = ["no such agent"] });
            default:
                return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["workId"] = ["already used"] });
        }
    }

    private static async Task<Ok<PageOf<WorkItemDto>>> ListWork([AsParameters] WorkQuery q, FbmcpDbContext db, CancellationToken ct)
    {
        IQueryable<WorkItem> query = db.WorkItems.AsNoTracking();
        if (q.Status is not null) query = query.Where(w => w.Status == q.Status);
        if (q.WorkflowId is not null) query = query.Where(w => w.WorkflowId == q.WorkflowId);
        if (q.AgentId is not null) query = query.Where(w => w.ClaimedBy == q.AgentId || w.TargetAgentId == q.AgentId);
        int total = await query.CountAsync(ct);
        List<WorkItem> items = await query.OrderByDescending(w => w.CreatedAt).Skip((q.P - 1) * q.Size).Take(q.Size).ToListAsync(ct);
        return TypedResults.Ok(new PageOf<WorkItemDto>(items.Select(WorkItemDto.From).ToList(), q.P, q.Size, total));
    }

    private static async Task<Results<Ok<WorkItemDto>, NotFound>> GetWork(string workId, FbmcpDbContext db, CancellationToken ct) =>
        await db.WorkItems.AsNoTracking().FirstOrDefaultAsync(w => w.WorkId == workId, ct) is { } w
            ? TypedResults.Ok(WorkItemDto.From(w)) : TypedResults.NotFound();

    private static async Task<Results<Ok<WorkItemDto>, NotFound, Conflict>> CancelWork(
        string workId, ClaimsPrincipal principal, WorkService work, PortalActionLog log, FbmcpDbContext db, CancellationToken ct)
    {
        CancelOutcome outcome = await work.CancelAsync(workId, ct);
        if (outcome == CancelOutcome.NotFound)
        {
            return TypedResults.NotFound();
        }
        if (outcome == CancelOutcome.NotCancellable)
        {
            return TypedResults.Conflict();
        }
        await log.RecordAsync(KeycloakSetup.User(principal), "work.cancelled", "work", workId,
            new JsonObject { ["how"] = outcome == CancelOutcome.Cancelled ? "cancelled" : "cancel requested from the agent" }, ct);
        return TypedResults.Ok(WorkItemDto.From(await db.WorkItems.AsNoTracking().FirstAsync(w => w.WorkId == workId, ct)));
    }

    private static async Task<Results<Created<WorkItemDto>, Conflict>> RetryWork(
        string workId, ClaimsPrincipal principal, WorkService work, PortalActionLog log, CancellationToken ct)
    {
        PortalUser user = KeycloakSetup.User(principal);
        if (await work.RetryAsync(workId, user.Name, user.Id, ct) is not { Outcome: CreateWorkOutcome.Created, Item: { } item })
        {
            return TypedResults.Conflict();
        }
        await log.RecordAsync(user, "work.retried", "work", item.WorkId, new JsonObject { ["retryOf"] = workId }, ct);
        return TypedResults.Created($"/api/v1/work/{Uri.EscapeDataString(item.WorkId)}", WorkItemDto.From(item));
    }
}

/// <summary>The changed paths between two JSON documents, for config diffs in the portal.</summary>
internal static class JsonDiff
{
    public static void Compare(string path, JsonNode? a, JsonNode? b, List<ConfigChange> changes)
    {
        if (a is JsonObject oa && b is JsonObject ob)
        {
            foreach (string key in oa.Select(p => p.Key).Union(ob.Select(p => p.Key)).Order(StringComparer.Ordinal))
            {
                string child = path.Length == 0 ? key : path + "." + key;
                bool inA = oa.TryGetPropertyValue(key, out JsonNode? va);
                bool inB = ob.TryGetPropertyValue(key, out JsonNode? vb);
                if (!inA || !inB)
                {
                    changes.Add(new ConfigChange(child, va?.DeepClone(), vb?.DeepClone()));
                }
                else
                {
                    Compare(child, va, vb, changes);
                }
            }
        }
        else if (!JsonNode.DeepEquals(a, b))
        {
            changes.Add(new ConfigChange(path, a?.DeepClone(), b?.DeepClone()));
        }
    }
}
