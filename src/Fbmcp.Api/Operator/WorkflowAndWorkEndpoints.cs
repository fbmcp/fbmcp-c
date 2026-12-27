// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using System.Text.Json.Nodes;
using Fbmcp.Api.Auth;
using Fbmcp.Api.Core;
using Fbmcp.Api.Core.Configs;
using Fbmcp.Api.Core.Dashboards;
using Fbmcp.Api.Core.Ingest;
using Fbmcp.Api.Core.Portal;
using Fbmcp.Api.Core.Work;
using Fbmcp.Api.Data;
using Fbmcp.Api.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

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
        wf.MapDelete("/{workflowId}", DeleteWorkflow).WithName("deleteWorkflow").RequireAuthorization(Policies.Operator);

        // The cursor may hold record ids: operators only (docs/features/sources.md).
        wf.MapGet("/{workflowId}/source", GetSource).WithName("getWorkflowSource").RequireAuthorization(Policies.Operator);
        wf.MapDelete("/{workflowId}/source/cursor", ResetSourceCursor).WithName("resetWorkflowSourceCursor").RequireAuthorization(Policies.Operator);
        wf.MapPut("/{workflowId}/thresholds", StoreThresholds).WithName("storeWorkflowThresholds").RequireAuthorization(Policies.Operator);
        wf.MapPost("/{workflowId}/ingest", UploadWorkflowFiles)
            .WithName("uploadWorkflowFiles")
            .DisableAntiforgery()
            .Accepts<IFormFileCollection>("multipart/form-data")
            .WithMetadata(new RequestSizeLimitAttribute(536_870_912))
            .Produces<PortalUploadResponseDto>(StatusCodes.Status202Accepted)
            .Produces<ProblemDetails>(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status404NotFound)
            .Produces<ProblemDetails>(StatusCodes.Status413PayloadTooLarge)
            .Produces<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)
            .RequireAuthorization(Policies.Operator);

        api.MapGet("/ingest/upload-status", UploadStatus)
            .WithTags("Ingest")
            .WithName("getPortalUploadStatus")
            .RequireAuthorization(Policies.Viewer);

        RouteGroupBuilder work = api.MapGroup("/work").WithTags("Work");
        work.MapPost("", CreateWork).WithName("createWork").RequireAuthorization(Policies.Operator);
        work.MapGet("", ListWork).WithName("listWork").RequireAuthorization(Policies.Viewer);
        work.MapGet("/{workId}", GetWork).WithName("getWork").RequireAuthorization(Policies.Viewer);
        work.MapPost("/{workId}/cancel", CancelWork).WithName("cancelWork").RequireAuthorization(Policies.Operator);
        work.MapPost("/{workId}/retry", RetryWork).WithName("retryWork").RequireAuthorization(Policies.Operator);
    }

    /// <summary>The workflows, a page at a time; with <paramref name="preset"/> only those of that domain.</summary>
    private static async Task<Results<Ok<PageOf<WorkflowDto>>, ValidationProblem>> ListWorkflows(
        [AsParameters] PageQuery q, [FromQuery] string? preset, ConfigService configs, Datasets datasets,
        IOptions<AccessOptions> access, HttpContext http, CancellationToken ct)
    {
        bool hideStaff = RouteAudiences.HidesStaff(access.Value, http.User);
        if (preset is null)
        {
            (IReadOnlyList<Workflow> items, int total) = await configs.ListAsync(q.P, q.Size, ct);
            return TypedResults.Ok(new PageOf<WorkflowDto>(await DtosAsync(items, datasets, hideStaff, ct), q.P, q.Size, total));
        }
        if (!Presets.IsKnown(preset))
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                ["preset"] = [$"Unknown preset. Use one of: {string.Join(", ", Presets.All)}."],
            });
        }
        // The domain comes from each config, so filter before paging. An installation has tens of workflows, not thousands.
        (IReadOnlyList<Workflow> all, _) = await configs.ListAsync(1, int.MaxValue, ct);
        Dictionary<string, JsonObject?> sets = await datasets.OfAsync([.. all.Select(w => w.Id)], ct);
        Workflow[] matching = [.. all.Where(w => Presets.Of(sets.GetValueOrDefault(w.Id), w.Id) == preset)];
        Workflow[] page = [.. matching.Skip((q.P - 1) * q.Size).Take(q.Size)];
        return TypedResults.Ok(new PageOf<WorkflowDto>(await DtosAsync(page, datasets, hideStaff, ct), q.P, q.Size, matching.Length));
    }

    private static async Task<IReadOnlyList<WorkflowDto>> DtosAsync(
        IReadOnlyList<Workflow> items, Datasets datasets, bool hideStaff, CancellationToken ct)
    {
        string[] ids = [.. items.Select(w => w.Id)];
        Dictionary<string, JsonObject?> sets = await datasets.OfAsync(ids, ct);
        Dictionary<string, DedupedData> deduped = await datasets.DedupedAsync(ids, ct);
        Dictionary<string, string?> sources = hideStaff ? [] : await datasets.SourceKindsAsync(ids, ct);
        return [.. items.Select(w => WorkflowDto.From(
            w, sets.GetValueOrDefault(w.Id), deduped.GetValueOrDefault(w.Id), sources.GetValueOrDefault(w.Id)))];
    }

    private static async Task<Results<Ok<RevisionDto>, NotFound>> GetLatest(
        string workflowId, ConfigService configs, IOptions<AccessOptions> access, HttpContext http, CancellationToken ct)
    {
        if (await configs.GetLatestAsync(workflowId, ct) is not { } d)
        {
            return TypedResults.NotFound();
        }
        http.Response.Headers.ETag = d.ETag;
        return TypedResults.Ok(access.Value.HidesStaff(http.User) ? RevisionDto.ForCustomer(d) : RevisionDto.From(d));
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
        PortalUser user = PortalUserClaims.Of(principal);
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

    private static async Task<Results<Ok<WorkflowDeleteResponseDto>, NotFound, Conflict<ProblemDetails>, BadRequest>> DeleteWorkflow(
        string workflowId, ClaimsPrincipal principal, WorkflowLifecycleService lifecycle, PortalActionLog log, CancellationToken ct)
    {
        if (!Ids.IsWorkflowId(workflowId))
        {
            return TypedResults.BadRequest();
        }
        WorkflowDeleteResult r = await lifecycle.DeleteWorkflowAsync(workflowId, ct);
        if (r.Outcome == WorkflowDeleteOutcome.NotFound)
        {
            return TypedResults.NotFound();
        }
        if (r.Outcome == WorkflowDeleteOutcome.ActiveRuns)
        {
            return TypedResults.Conflict(new ProblemDetails
            {
                Title = "workflow has active runs",
                Detail = $"Wait for active runs of '{workflowId}' to finish before deleting it.",
                Status = StatusCodes.Status409Conflict,
            });
        }
        await log.RecordAsync(PortalUserClaims.Of(principal), "workflow.deleted", "workflow", workflowId,
            new JsonObject { ["detachedAgents"] = new JsonArray([.. (r.DetachedAgents ?? []).Select(a => (JsonNode?)a)]) }, ct);
        return TypedResults.Ok(new WorkflowDeleteResponseDto(workflowId, r.DetachedAgents ?? []));
    }

    private static async Task<Results<Ok<WorkflowDto>, NotFound, ValidationProblem>> StoreThresholds(
        string workflowId, [FromBody] StoreThresholdsRequest body, ClaimsPrincipal principal, FbmcpDbContext db,
        PortalActionLog log, TimeProvider time, Datasets datasets, CancellationToken ct)
    {
        if (await db.Workflows.FirstOrDefaultAsync(w => w.Id == workflowId && w.LatestRevision > 0, ct) is not { } workflow)
        {
            return TypedResults.NotFound();
        }
        var errors = new Dictionary<string, string[]>();
        ThresholdRules.Check(body.Thresholds, ThresholdRules.All, "", errors);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }
        workflow.Thresholds = body.Thresholds is { Count: > 0 } t ? t.ToJsonString() : null;
        workflow.UpdatedAt = time.GetUtcNow();
        await db.SaveChangesAsync(ct);
        PortalUser user = PortalUserClaims.Of(principal);
        await log.RecordAsync(user, "thresholds.stored", "workflow", workflowId, new JsonObject { ["thresholds"] = body.Thresholds?.DeepClone() }, ct);
        return TypedResults.Ok(WorkflowDto.From(workflow, (await datasets.OfAsync([workflowId], ct)).GetValueOrDefault(workflowId),
            (await datasets.DedupedAsync([workflowId], ct)).GetValueOrDefault(workflowId),
            (await datasets.SourceKindsAsync([workflowId], ct)).GetValueOrDefault(workflowId)));
    }

    /// <summary>The cursor and read lease of a workflow that reads a source.</summary>
    private static async Task<Results<Ok<SourceStateDto>, NotFound>> GetSource(
        string workflowId, Fbmcp.Api.Core.Runs.SourceCursors sources, CancellationToken ct) =>
        Ids.IsWorkflowId(workflowId) && await sources.GetAsync(workflowId, ct) is { } st
            ? TypedResults.Ok(SourceStateDto.From(st))
            : TypedResults.NotFound();

    /// <summary>Forgets the cursor: the next read starts from the beginning of the source.</summary>
    private static async Task<Results<NoContent, NotFound, Conflict<ProblemDetails>>> ResetSourceCursor(
        string workflowId, ClaimsPrincipal principal, Fbmcp.Api.Core.Runs.SourceCursors sources, PortalActionLog log, CancellationToken ct)
    {
        Fbmcp.Api.Core.Runs.SourceOutcome outcome = Ids.IsWorkflowId(workflowId)
            ? await sources.ResetAsync(workflowId, ct)
            : Fbmcp.Api.Core.Runs.SourceOutcome.NotFound;
        if (outcome == Fbmcp.Api.Core.Runs.SourceOutcome.Conflict)
        {
            return TypedResults.Conflict(new ProblemDetails { Title = "a read is in progress", Detail = "try again after the current read ends", Status = 409 });
        }
        if (outcome != Fbmcp.Api.Core.Runs.SourceOutcome.Ok)
        {
            return TypedResults.NotFound();
        }
        await log.RecordAsync(PortalUserClaims.Of(principal), "source.cursor.reset", "workflow", workflowId, new JsonObject(), ct);
        return TypedResults.NoContent();
    }

    private static async Task<Results<Created<WorkItemDto>, Ok<WorkItemDto>, ValidationProblem>> CreateWork(
        [FromBody] CreateWorkRequest body, ClaimsPrincipal principal, WorkService work, PortalActionLog log,
        Fbmcp.Api.Core.Runs.SourceCursors sources, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        if (!Ids.IsWorkflowId(body.WorkflowId)) errors["workflowId"] = ["not a workflow id"];
        // A workflow that reads an API or a database takes no archives (docs/features/sources.md).
        else if (await sources.ReadsSourceAsync(body.WorkflowId, ct))
        {
            if (body.Archives is { Count: > 0 }) errors["archives"] = ["the workflow reads a source; it takes no archives"];
        }
        else if (body.Archives is null || body.Archives.Count == 0 || body.Archives.Any(string.IsNullOrWhiteSpace)) errors["archives"] = ["at least one archive path"];
        if (body.Sets?.Any(s => !s.Contains('=', StringComparison.Ordinal)) == true) errors["sets"] = ["each set is path=value"];
        if (body.TargetAgentId is not null && !Ids.IsAgentId(body.TargetAgentId)) errors["targetAgentId"] = ["not an agent id"];
        if (body.WorkId is not null && !Ids.IsWorkId(body.WorkId)) errors["workId"] = ["1-128 characters"];
        if (body.RequestId is { Length: > 128 }) errors["requestId"] = ["at most 128 characters"];
        if (body.Revision is < 1) errors["revision"] = ["1 or more"];
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }
        PortalUser user = PortalUserClaims.Of(principal);
        (CreateWorkOutcome outcome, WorkItem? item) = await work.CreateAsync(new CreateWork(
            body.WorkflowId, body.Revision, body.Archives ?? [], body.Sets ?? [], body.TargetAgentId, body.RequestId, body.WorkId, user.Name, user.Id), ct);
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

    private static async Task<Ok<PageOf<WorkItemDto>>> ListWork(
        [AsParameters] WorkQuery q, ClaimsPrincipal p, IOptions<AccessOptions> access, FbmcpDbContext db, CancellationToken ct)
    {
        IQueryable<WorkItem> query = db.WorkItems.AsNoTracking();
        if (q.Status is not null) query = query.Where(w => w.Status == q.Status);
        if (q.WorkflowId is not null) query = query.Where(w => w.WorkflowId == q.WorkflowId);
        if (q.AgentId is not null) query = query.Where(w => w.ClaimedBy == q.AgentId || w.TargetAgentId == q.AgentId);
        int total = await query.CountAsync(ct);
        List<WorkItem> items = await query.OrderByDescending(w => w.CreatedAt).Skip((q.P - 1) * q.Size).Take(q.Size).ToListAsync(ct);
        bool hideStaff = access.Value.HidesStaff(p);
        return TypedResults.Ok(new PageOf<WorkItemDto>(items.Select(w => WorkItemDto.From(w, hideStaff)).ToList(), q.P, q.Size, total));
    }

    private static async Task<Results<Ok<WorkItemDto>, NotFound>> GetWork(
        string workId, ClaimsPrincipal p, IOptions<AccessOptions> access, FbmcpDbContext db, CancellationToken ct) =>
        await db.WorkItems.AsNoTracking().FirstOrDefaultAsync(w => w.WorkId == workId, ct) is { } w
            ? TypedResults.Ok(WorkItemDto.From(w, access.Value.HidesStaff(p))) : TypedResults.NotFound();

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
        await log.RecordAsync(PortalUserClaims.Of(principal), "work.cancelled", "work", workId,
            new JsonObject { ["how"] = outcome == CancelOutcome.Cancelled ? "cancelled" : "cancel requested from the agent" }, ct);
        return TypedResults.Ok(WorkItemDto.From(await db.WorkItems.AsNoTracking().FirstAsync(w => w.WorkId == workId, ct)));
    }

    private static async Task<Results<Created<WorkItemDto>, Conflict>> RetryWork(
        string workId, ClaimsPrincipal principal, WorkService work, PortalActionLog log, CancellationToken ct)
    {
        PortalUser user = PortalUserClaims.Of(principal);
        if (await work.RetryAsync(workId, user.Name, user.Id, ct) is not { Outcome: CreateWorkOutcome.Created, Item: { } item })
        {
            return TypedResults.Conflict();
        }
        await log.RecordAsync(user, "work.retried", "work", item.WorkId, new JsonObject { ["retryOf"] = workId }, ct);
        return TypedResults.Created($"/api/v1/work/{Uri.EscapeDataString(item.WorkId)}", WorkItemDto.From(item));
    }

    private static Ok<PortalUploadStatusDto> UploadStatus(PortalIngestService ingest)
    {
        string? why = ingest.Unavailable();
        return TypedResults.Ok(new PortalUploadStatusDto(why is null, why, ingest.MaxUploadBytes, ingest.MaxFiles));
    }

    private static async Task<IResult> UploadWorkflowFiles(
        string workflowId,
        ClaimsPrincipal principal,
        PortalIngestService ingest,
        IOptions<PortalIngestOptions> options,
        IServer server,
        PortalActionLog log,
        HttpContext http,
        CancellationToken ct)
    {
        if (!Ids.IsWorkflowId(workflowId))
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["workflowId"] = ["must be a valid workflow id"] });
        }
        if (ingest.Unavailable() is { } why)
        {
            return TypedResults.Problem(detail: why, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        if (string.IsNullOrEmpty(http.Request.ContentType)
            || !MediaTypeHeaderValue.TryParse(http.Request.ContentType, out MediaTypeHeaderValue? contentType)
            || !contentType.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase)
            || !HeaderUtilities.RemoveQuotes(contentType.Boundary).HasValue)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["contentType"] = ["expected multipart/form-data request"] });
        }

        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodyLimit)
        {
            bodyLimit.MaxRequestBodySize = ingest.MaxUploadBytes;
        }

        string boundary = HeaderUtilities.RemoveQuotes(contentType.Boundary).Value!;
        var reader = new MultipartReader(boundary, http.Request.Body);

        string runDir = ingest.AllocateRunDir(out string runId);
        var inputPaths = new List<string>();
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long totalBytes = 0;
        string? terminalOverride = null;

        try
        {
            while (await reader.ReadNextSectionAsync(ct) is { } section)
            {
                if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out ContentDispositionHeaderValue? cd))
                    continue;

                string? name = HeaderUtilities.RemoveQuotes(cd.Name).Value;
                string? fileName = HeaderUtilities.RemoveQuotes(cd.FileNameStar).Value
                    ?? HeaderUtilities.RemoveQuotes(cd.FileName).Value;

                if (!string.IsNullOrEmpty(fileName))
                {
                    if (inputPaths.Count >= ingest.MaxFiles)
                    {
                        PortalIngestService.CleanupRunDir(runDir);
                        return TypedResults.ValidationProblem(new Dictionary<string, string[]>
                        {
                            ["files"] = [$"at most {ingest.MaxFiles} files may be uploaded at once"],
                        });
                    }
                    string safeName = PortalIngestService.SafeUploadName(fileName, usedNames);
                    string targetPath = Path.Combine(runDir, "input", safeName);
                    await using (var fs = new FileStream(targetPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                    {
                        byte[] buf = new byte[81920];
                        int n;
                        while ((n = await section.Body.ReadAsync(buf, ct)) > 0)
                        {
                            totalBytes += n;
                            if (totalBytes > ingest.MaxUploadBytes)
                            {
                                PortalIngestService.CleanupRunDir(runDir);
                                return TypedResults.Problem(
                                    detail: $"upload exceeds maximum of {ingest.MaxUploadBytes / (1024 * 1024)} MB",
                                    statusCode: StatusCodes.Status413PayloadTooLarge);
                            }
                            await fs.WriteAsync(buf.AsMemory(0, n), ct);
                        }
                    }
                    inputPaths.Add(targetPath);
                }
                else if (string.Equals(name, "terminal", StringComparison.OrdinalIgnoreCase))
                {
                    using var sr = new StreamReader(section.Body, leaveOpen: true);
                    string rawVal = await sr.ReadToEndAsync(ct);
                    if (rawVal.Length <= 256)
                    {
                        string trimmed = rawVal.Trim();
                        if (trimmed.Length > 0) terminalOverride = trimmed;
                    }
                }
            }
        }
        catch
        {
            PortalIngestService.CleanupRunDir(runDir);
            throw;
        }

        string baseUrl = ResolveSelfBaseUrl(options.Value.SelfBaseUrl, server, http.Request);
        PortalUser user = PortalUserClaims.Of(principal);
        PortalUploadOutcome outcome = await ingest.StartRunAsync(
            workflowId, runId, runDir, inputPaths, totalBytes, terminalOverride, baseUrl, user.Name, ct);

        if (!outcome.Accepted || outcome.Started is not { } started)
        {
            return outcome.StatusCode switch
            {
                404 => TypedResults.NotFound(),
                400 => TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["upload"] = [outcome.Error ?? "invalid request"] }),
                _ => TypedResults.Problem(detail: outcome.Error, statusCode: outcome.StatusCode),
            };
        }

        await log.RecordAsync(user, "workflow.ingest.uploaded", "workflow", workflowId,
            new JsonObject
            {
                ["runId"] = started.RunId,
                ["files"] = started.FileCount,
                ["bytes"] = started.TotalBytes,
            }, ct);

        return TypedResults.Accepted(
            $"/api/v1/runs/{Uri.EscapeDataString(started.RunId)}",
            new PortalUploadResponseDto(started.RunId, started.WorkflowId, started.FileCount, started.TotalBytes));
    }

    private static string ResolveSelfBaseUrl(string? configured, IServer server, HttpRequest req)
    {
        if (!string.IsNullOrWhiteSpace(configured)) return configured.TrimEnd('/');
        if (server.Features.Get<IServerAddressesFeature>()?.Addresses is { Count: > 0 } addrs)
        {
            foreach (string raw in addrs)
            {
                string candidate = raw
                    .Replace("://0.0.0.0:", "://127.0.0.1:", StringComparison.Ordinal)
                    .Replace("://[::]:", "://127.0.0.1:", StringComparison.Ordinal)
                    .Replace("://+:", "://127.0.0.1:", StringComparison.Ordinal)
                    .Replace("://*:", "://127.0.0.1:", StringComparison.Ordinal);
                if (Uri.TryCreate(candidate, UriKind.Absolute, out Uri? u))
                {
                    return $"{u.Scheme}://{u.Authority}";
                }
            }
        }
        return $"{req.Scheme}://{req.Host}";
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
