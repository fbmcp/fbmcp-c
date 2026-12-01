// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fbmcp.Api.Agents;
using Fbmcp.Api.Auth;
using Fbmcp.Api.Core.Ingest;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace Fbmcp.Api.Ingest;

/// <summary>
/// Rows and summaries from fbmdr's http reporter (Q14, docs/plan.md 5.8), with the agent's own token.
/// The body is {"request": n, "rows": [...]}, made by the reporter's body template.
/// </summary>
internal static class IngestEndpoints
{
    public const string Group = "ingest";

    public static void Map(IEndpointRouteBuilder app)
    {
        RouteGroupBuilder g = app.MapGroup("/ingest").WithGroupName(Group).RequireAuthorization(Policies.Agent).WithTags("Ingest")
            .WithMetadata(new ProducesResponseTypeAttribute(StatusCodes.Status401Unauthorized), new ProducesResponseTypeAttribute(StatusCodes.Status403Forbidden));
        g.MapPost("/rows", Rows).WithName("ingestRows").Accepts<JsonObject>("application/json");
        g.MapPost("/summaries", Summaries).WithName("ingestSummaries");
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
            return Answer(await ingest.IngestRowsAsync(Claims.AgentOf(user), doc.RootElement, ct));
        }
    }

    private static async Task<Results<NoContent, ValidationProblem, StatusCodeHttpResult>> Summaries(
        [FromBody] JsonObject body, ClaimsPrincipal user, IngestService ingest, CancellationToken ct) =>
        Answer(await ingest.IngestSummariesAsync(Claims.AgentOf(user), body, ct));

    private static Results<NoContent, ValidationProblem, StatusCodeHttpResult> Answer(IngestResult r) => r.Outcome switch
    {
        IngestOutcome.Stored or IngestOutcome.Duplicate => TypedResults.NoContent(),
        IngestOutcome.Forbidden => AgentEndpoints.Forbidden(),
        _ => TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["body"] = [r.Error ?? "invalid"] }),
    };
}
