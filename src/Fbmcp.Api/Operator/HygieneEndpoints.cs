// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using Fbmcp.Api.Auth;
using Fbmcp.Api.Core;
using Fbmcp.Api.Core.Hygiene;
using Fbmcp.Api.Core.Portal;
using Fbmcp.Api.Core.Search;
using Fbmcp.Api.Data;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Fbmcp.Api.Operator;

internal sealed record WorkflowRetentionDto(
    string WorkflowId,
    int RunResultsDays,
    string UpdatedBy,
    DateTimeOffset UpdatedAt);

internal sealed record RetentionDefaultsDto(int ReportRowsDays, int SummariesDays, int RunResultsDays);

internal sealed record RetentionPoliciesResponseDto(RetentionDefaultsDto Defaults, IReadOnlyList<WorkflowRetentionDto> Overrides);

internal sealed record SaveWorkflowRetentionRequest(int RunResultsDays);

internal sealed record LogPatternClusterDto(
    string Id,
    string Template,
    int Count,
    double Share,
    int BaselineCount,
    double? Lift,
    bool IsNew,
    string Sample,
    IReadOnlyList<string> Sources,
    IReadOnlyList<int> Buckets);

internal sealed record LogPatternsResponseDto(int TotalLines, IReadOnlyList<LogPatternClusterDto> Clusters);

/// <summary>Operator endpoints for per-workflow retention policies and log pattern clustering.</summary>
internal static class HygieneEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        RouteGroupBuilder ret = api.MapGroup("/settings/retention").WithTags("Settings");
        ret.MapGet("", ListRetention).WithName("getRetentionPolicies");
        ret.MapPut("/{workflowId}", SaveRetention).WithName("storeWorkflowRetention");
        ret.MapDelete("/{workflowId}", DeleteRetention).WithName("deleteWorkflowRetention");

        api.MapGet("/rows/patterns", GetPatterns).WithTags("Rows").WithName("getRowPatterns");
    }

    private static async Task<Ok<RetentionPoliciesResponseDto>> ListRetention(
        HygieneService svc, IOptions<RetentionOptions> opts, CancellationToken ct)
    {
        IReadOnlyList<WorkflowRetentionPolicy> rows = await svc.ListRetentionAsync(ct);
        RetentionOptions o = opts.Value;
        return TypedResults.Ok(new RetentionPoliciesResponseDto(
            new RetentionDefaultsDto(o.ReportRowsDays, o.SummariesDays, o.RunResultsDays),
            [.. rows.Select(r => new WorkflowRetentionDto(r.WorkflowId, r.RunResultsDays, r.UpdatedBy, r.UpdatedAt))]));
    }

    private static async Task<Results<Ok<WorkflowRetentionDto>, ValidationProblem>> SaveRetention(
        string workflowId, [FromBody] SaveWorkflowRetentionRequest body,
        ClaimsPrincipal principal, HygieneService svc, PortalActionLog log, CancellationToken ct)
    {
        if (!Ids.IsWorkflowId(workflowId))
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["workflowId"] = ["Invalid workflow id."] });
        PortalUser user = PortalUserClaims.Of(principal);
        WorkflowRetentionPolicy saved = await svc.SaveRetentionAsync(workflowId, body.RunResultsDays, user.Name, ct);
        await log.RecordAsync(user, "workflow-retention.stored", "workflow", workflowId, null, ct);
        return TypedResults.Ok(new WorkflowRetentionDto(saved.WorkflowId, saved.RunResultsDays, saved.UpdatedBy, saved.UpdatedAt));
    }

    private static async Task<Results<NoContent, NotFound>> DeleteRetention(
        string workflowId, ClaimsPrincipal principal, HygieneService svc, PortalActionLog log, CancellationToken ct)
    {
        if (!await svc.DeleteRetentionAsync(workflowId, ct)) return TypedResults.NotFound();
        await log.RecordAsync(PortalUserClaims.Of(principal), "workflow-retention.deleted", "workflow", workflowId, null, ct);
        return TypedResults.NoContent();
    }

    private static async Task<Ok<LogPatternsResponseDto>> GetPatterns(
        string? workflow, DateTimeOffset? from, DateTimeOffset? to, string? terminal, string? q,
        int? maxClusters, int? sampleLimit, LogPatternService svc, CancellationToken ct)
    {
        var filter = new RowFilter
        {
            Workflow = workflow,
            From = from,
            To = to,
            Terminal = terminal,
            Text = q,
        };
        LogPatternResult res = await svc.ClusterAsync(filter, maxClusters ?? 40, sampleLimit ?? 1500, ct);
        return TypedResults.Ok(new LogPatternsResponseDto(
            res.TotalLines,
            [.. res.Clusters.Select(c => new LogPatternClusterDto(
                c.Id, c.Template, c.Count, c.Share, c.BaselineCount, c.Lift, c.IsNew, c.Sample, c.Sources, c.Buckets))]));
    }
}
