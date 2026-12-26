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

internal sealed record CustomRedactionRuleDto(string Id, string Name, string Pattern, string? Replacement, bool Enabled);

internal sealed record HygieneSettingsDto(
    bool Enabled,
    string Mode,
    IReadOnlyDictionary<string, bool> Detectors,
    IReadOnlyList<string> BuiltInDetectors,
    IReadOnlyList<CustomRedactionRuleDto> CustomRules,
    string ETag);

internal sealed record SaveHygieneSettingsRequest(
    bool Enabled,
    string Mode,
    IReadOnlyDictionary<string, bool>? Detectors,
    IReadOnlyList<CustomRedactionRuleDto>? CustomRules);

internal sealed record TestHygieneRequest(
    string Sample,
    bool Enabled,
    string Mode,
    IReadOnlyDictionary<string, bool>? Detectors,
    IReadOnlyList<CustomRedactionRuleDto>? CustomRules);

internal sealed record RedactionMatchDto(string Rule, int Count);

internal sealed record TestHygieneResponseDto(string Redacted, int MatchCount, IReadOnlyList<RedactionMatchDto> Matches);

internal sealed record WorkflowRetentionDto(
    string WorkflowId,
    int HotRowsDays,
    int WarmSummariesDays,
    int RunResultsDays,
    string UpdatedBy,
    DateTimeOffset UpdatedAt);

internal sealed record RetentionDefaultsDto(int ReportRowsDays, int SummariesDays, int RunResultsDays);

internal sealed record RetentionPoliciesResponseDto(RetentionDefaultsDto Defaults, IReadOnlyList<WorkflowRetentionDto> Overrides);

internal sealed record SaveWorkflowRetentionRequest(int HotRowsDays, int WarmSummariesDays, int RunResultsDays);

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

/// <summary>Operator endpoints for PII/secret scrubbing, per-workflow retention policies, and log pattern clustering.</summary>
internal static class HygieneEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        RouteGroupBuilder hyg = api.MapGroup("/settings/hygiene").WithTags("Settings");
        hyg.MapGet("", GetHygiene).WithName("getHygieneSettings").RequireAuthorization(Policies.Operator);
        hyg.MapPut("", SaveHygiene).WithName("storeHygieneSettings")
            .Produces(StatusCodes.Status412PreconditionFailed).RequireAuthorization(Policies.Admin);
        hyg.MapPost("/test", TestHygiene).WithName("testHygieneRedaction").RequireAuthorization(Policies.Operator);

        RouteGroupBuilder ret = api.MapGroup("/settings/retention").WithTags("Settings");
        ret.MapGet("", ListRetention).WithName("getRetentionPolicies").RequireAuthorization(Policies.Operator);
        ret.MapPut("/{workflowId}", SaveRetention).WithName("storeWorkflowRetention").RequireAuthorization(Policies.Admin);
        ret.MapDelete("/{workflowId}", DeleteRetention).WithName("deleteWorkflowRetention").RequireAuthorization(Policies.Admin);

        api.MapGet("/rows/patterns", GetPatterns).WithTags("Rows").WithName("getRowPatterns").RequireAuthorization(Policies.Viewer);
    }

    private static async Task<Ok<HygieneSettingsDto>> GetHygiene(HygieneService svc, HttpContext http, CancellationToken ct)
    {
        HygieneConfig cfg = await svc.GetAsync(ct);
        http.Response.Headers.ETag = cfg.ETag;
        return TypedResults.Ok(ToDto(cfg));
    }

    private static async Task<Results<Ok<HygieneSettingsDto>, StatusCodeHttpResult>> SaveHygiene(
        [FromBody] SaveHygieneSettingsRequest body, [FromHeader(Name = "If-Match")] string? ifMatch,
        ClaimsPrincipal principal, HygieneService svc, PortalActionLog log, HttpContext http, CancellationToken ct)
    {
        PortalUser user = PortalUserClaims.Of(principal);
        List<CustomRedactionRule> rules = [.. (body.CustomRules ?? []).Select(r => new CustomRedactionRule(
            string.IsNullOrWhiteSpace(r.Id) ? Guid.NewGuid().ToString("N")[..8] : r.Id,
            r.Name ?? "", r.Pattern ?? "", r.Replacement, r.Enabled))];
        if (await svc.SaveAsync(ifMatch, body.Enabled, body.Mode ?? "mask", body.Detectors ?? new Dictionary<string, bool>(), rules, user.Name, ct) is not { } saved)
            return TypedResults.StatusCode(StatusCodes.Status412PreconditionFailed);

        await log.RecordAsync(user, "hygiene-settings.stored", "settings", "hygiene", null, ct);
        http.Response.Headers.ETag = saved.ETag;
        return TypedResults.Ok(ToDto(saved));
    }

    private static Ok<TestHygieneResponseDto> TestHygiene([FromBody] TestHygieneRequest body)
    {
        List<CustomRedactionRule> rules = [.. (body.CustomRules ?? []).Select(r => new CustomRedactionRule(
            r.Id ?? "", r.Name ?? "", r.Pattern ?? "", r.Replacement, r.Enabled))];
        var cfg = new HygieneConfig(body.Enabled, body.Mode ?? "mask", body.Detectors ?? RedactionEngine.DefaultDetectors, rules, 0);
        RedactionTestOutcome outcome = RedactionEngine.Scrub(body.Sample ?? "", cfg);
        return TypedResults.Ok(new TestHygieneResponseDto(
            outcome.Redacted, outcome.MatchCount,
            [.. outcome.Matches.Select(m => new RedactionMatchDto(m.Rule, m.Count))]));
    }

    private static async Task<Ok<RetentionPoliciesResponseDto>> ListRetention(
        HygieneService svc, IOptions<RetentionOptions> opts, CancellationToken ct)
    {
        IReadOnlyList<WorkflowRetentionPolicy> rows = await svc.ListRetentionAsync(ct);
        RetentionOptions o = opts.Value;
        return TypedResults.Ok(new RetentionPoliciesResponseDto(
            new RetentionDefaultsDto(o.ReportRowsDays, o.SummariesDays, o.RunResultsDays),
            [.. rows.Select(r => new WorkflowRetentionDto(r.WorkflowId, r.HotRowsDays, r.WarmSummariesDays, r.RunResultsDays, r.UpdatedBy, r.UpdatedAt))]));
    }

    private static async Task<Results<Ok<WorkflowRetentionDto>, ValidationProblem>> SaveRetention(
        string workflowId, [FromBody] SaveWorkflowRetentionRequest body,
        ClaimsPrincipal principal, HygieneService svc, PortalActionLog log, CancellationToken ct)
    {
        if (!Ids.IsWorkflowId(workflowId))
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["workflowId"] = ["Invalid workflow id."] });
        PortalUser user = PortalUserClaims.Of(principal);
        WorkflowRetentionPolicy saved = await svc.SaveRetentionAsync(workflowId, body.HotRowsDays, body.WarmSummariesDays, body.RunResultsDays, user.Name, ct);
        await log.RecordAsync(user, "workflow-retention.stored", "workflow", workflowId, null, ct);
        return TypedResults.Ok(new WorkflowRetentionDto(saved.WorkflowId, saved.HotRowsDays, saved.WarmSummariesDays, saved.RunResultsDays, saved.UpdatedBy, saved.UpdatedAt));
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

    private static HygieneSettingsDto ToDto(HygieneConfig cfg) => new(
        cfg.Enabled,
        cfg.Mode,
        cfg.Detectors,
        RedactionEngine.BuiltInDetectors,
        [.. cfg.CustomRules.Select(r => new CustomRedactionRuleDto(r.Id, r.Name, r.Pattern, r.Replacement, r.Enabled))],
        cfg.ETag);
}
