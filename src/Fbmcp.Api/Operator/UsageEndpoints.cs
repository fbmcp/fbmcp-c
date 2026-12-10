// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using Fbmcp.Api.Auth;
using Fbmcp.Api.Core.Portal;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace Fbmcp.Api.Operator;

internal sealed record UsageBatchRequest(string SessionId, IReadOnlyList<UsageEventInput> Events);

internal sealed record UsageQuery
{
    public DateTimeOffset? From { get; init; }
    public DateTimeOffset? To { get; init; }
    public string? UserId { get; init; }
}

/// <summary>Where users spend time in the portal: the browser reports it, admins read it (docs/features/usage.md).</summary>
internal static class UsageEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        RouteGroupBuilder g = api.MapGroup("/usage").WithTags("Usage");
        g.MapPost("", Record).WithName("recordUsage").RequireAuthorization(Policies.Viewer);
        g.MapGet("", Report).WithName("getUsage").RequireAuthorization(Policies.Admin);
    }

    private static async Task<Results<NoContent, ValidationProblem>> Record(
        [FromBody] UsageBatchRequest body, ClaimsPrincipal p, UsageService usage, CancellationToken ct)
    {
        IReadOnlyDictionary<string, string[]> errors = usage.Validate(body?.SessionId, body?.Events);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }
        await usage.RecordAsync(PortalUserClaims.Of(p), body!.SessionId, body.Events, ct);
        return TypedResults.NoContent();
    }

    private static async Task<Results<Ok<UsageReport>, ValidationProblem>> Report([AsParameters] UsageQuery q, UsageService usage, TimeProvider time, CancellationToken ct)
    {
        DateTimeOffset to = q.To ?? time.GetUtcNow();
        DateTimeOffset from = q.From ?? to.AddDays(-30);
        if (from >= to || to - from > TimeSpan.FromDays(UsageService.MaxRangeDays))
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["from"] = [$"from must be before to, at most {UsageService.MaxRangeDays} days apart"] });
        }
        return TypedResults.Ok(await usage.ReportAsync(from, to, q.UserId, ct));
    }
}
