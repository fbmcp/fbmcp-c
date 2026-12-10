// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fbmcp.Api.Agents;
using Fbmcp.Api.Auth;
using Fbmcp.Api.Core.Ingest;
using Fbmcp.Api.Core.Segments;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

using Fbmcp.Api.Core.Licensing;
using Fbmcp.Api.Licensing;

namespace Fbmcp.Api.Ingest;

/// <summary>
/// Rows and summaries from the agent (docs/features/ingest.md), with the agent's own token. Rows come as segments
/// (/ingest/segments) or, from fbmdr's http reporter, as {"request": n, "rows": [...]} (/ingest/rows).
/// </summary>
internal static class IngestEndpoints
{
    public const string Group = "ingest";

    public static void Map(IEndpointRouteBuilder app)
    {
        RouteGroupBuilder g = app.MapGroup("/ingest").WithGroupName(Group).RequireAuthorization(Policies.Agent).WithTags("Ingest")
            .WithMetadata(new RequiresLicense(StatusCodes.Status403Forbidden, LicenseProducts.FbmcpC))
            .WithMetadata(new ProducesResponseTypeAttribute(StatusCodes.Status401Unauthorized), new ProducesResponseTypeAttribute(StatusCodes.Status403Forbidden));
        g.MapPost("/rows", Rows).WithName("ingestRows").Accepts<JsonObject>("application/json");
        g.MapPost("/summaries", Summaries).WithName("ingestSummaries");
        g.MapPost("/categories", Categories).WithName("ingestCategories");
        g.MapPost("/measures", Measures).WithName("ingestMeasures");
        g.MapPost("/rules", Rules).WithName("ingestRules");
        g.MapPost("/segments", Segments).WithName("ingestSegments").Accepts<byte[]>(SegmentFormat.MediaType);
        g.MapPost("/runs", RunEnd).WithName("ingestRuns");
        g.MapPost("/snapshots", EndSnapshot).WithName("ingestSnapshots");
    }

    /// <summary>A snapshot run's end (docs/features/datasets.md): commit replaces the workflow's earlier runs, abort drops this one.</summary>
    private static async Task<Results<NoContent, ValidationProblem, StatusCodeHttpResult, ProblemHttpResult>> EndSnapshot(
        [FromBody] JsonObject body, ClaimsPrincipal user, Fbmcp.Api.Core.Runs.Snapshots snapshots, CancellationToken ct)
    {
        IngestResult r = await snapshots.EndAsync(AgentClaims.AgentOf(user), body, ct);
        return r.Outcome switch
        {
            IngestOutcome.Conflict => TypedResults.Problem(r.Error, statusCode: StatusCodes.Status409Conflict),
            IngestOutcome.Stored or IngestOutcome.Duplicate => TypedResults.NoContent(),
            IngestOutcome.Forbidden => AgentEndpoints.Forbidden(),
            _ => TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["body"] = [r.Error ?? "invalid"] }),
        };
    }

    private static async Task<Results<NoContent, ValidationProblem, StatusCodeHttpResult>> Rows(
        HttpRequest request, ClaimsPrincipal user, IngestService ingest, CancellationToken ct)
    {
        JsonDocument doc;
        try
        {
            doc = await JsonDocument.ParseAsync(request.Body, cancellationToken: ct);
        }
        catch (JsonException)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["body"] = ["invalid json"] });
        }
        using (doc)
        {
            return Answer(await ingest.IngestRowsAsync(AgentClaims.AgentOf(user), doc.RootElement, ct));
        }
    }

    /// <summary>The agent's compressed segments (docs/segment-format.md): stored as they arrive, never parsed as JSON.</summary>
    private static async Task<Results<NoContent, ValidationProblem, StatusCodeHttpResult>> Segments(
        HttpRequest request, ClaimsPrincipal user, IngestService ingest, CancellationToken ct)
    {
        using var body = new MemoryStream(request.ContentLength is > 0 and < MaxSegmentBody ? (int)request.ContentLength : 1 << 16);
        await request.Body.CopyToAsync(body, ct);
        return Answer(await ingest.IngestSegmentsAsync(AgentClaims.AgentOf(user), body.GetBuffer().AsMemory(0, (int)body.Length), ct));
    }

    private const int MaxSegmentBody = 32 * 1024 * 1024;

    private static async Task<Results<NoContent, ValidationProblem, StatusCodeHttpResult>> Summaries(
        [FromBody] JsonObject body, ClaimsPrincipal user, IngestService ingest, CancellationToken ct) =>
        Answer(await ingest.IngestSummariesAsync(AgentClaims.AgentOf(user), body, ct));

    private static async Task<Results<NoContent, ValidationProblem, StatusCodeHttpResult>> Categories(
        [FromBody] JsonObject body, ClaimsPrincipal user, IngestService ingest, CancellationToken ct) =>
        Answer(await ingest.IngestCategoriesAsync(AgentClaims.AgentOf(user), body, ct));

    /// <summary>A dataset's measures per day and dimension value, from fbmcp-w (docs/features/measures.md).</summary>
    private static async Task<Results<NoContent, ValidationProblem, StatusCodeHttpResult>> Measures(
        [FromBody] JsonObject body, ClaimsPrincipal user, IngestService ingest, CancellationToken ct) =>
        Answer(await ingest.IngestMeasuresAsync(AgentClaims.AgentOf(user), body, ct));

    /// <summary>How a cycle or local run ended (docs/features/runs.md): its status, times and statistics.</summary>
    private static async Task<Results<NoContent, ValidationProblem, StatusCodeHttpResult>> RunEnd(
        [FromBody] JsonObject body, ClaimsPrincipal user, IngestService ingest, CancellationToken ct) =>
        Answer(await ingest.IngestRunAsync(AgentClaims.AgentOf(user), body, ct));

    /// <summary>Rule summary rows from fbmcp-w's rule summary reporter (docs/features/rules.md).</summary>
    private static async Task<Results<NoContent, ValidationProblem, StatusCodeHttpResult>> Rules(
        [FromBody] JsonObject body, ClaimsPrincipal user, IngestService ingest, CancellationToken ct) =>
        Answer(await ingest.IngestRulesAsync(AgentClaims.AgentOf(user), body, ct));

    private static Results<NoContent, ValidationProblem, StatusCodeHttpResult> Answer(IngestResult r) => r.Outcome switch
    {
        IngestOutcome.Stored or IngestOutcome.Duplicate => TypedResults.NoContent(),
        IngestOutcome.Forbidden => AgentEndpoints.Forbidden(),
        _ => TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["body"] = [r.Error ?? "invalid"] }),
    };
}
