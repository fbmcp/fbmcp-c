// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using System.Text.Json.Nodes;
using Fbmcp.Api.Auth;
using Fbmcp.Api.Core.Assistant;
using Fbmcp.Api.Core.Portal;
using Fbmcp.Api.Core;
using Fbmcp.Api.Hosting;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Fbmcp.Api.Operator;

/// <summary>
/// What the installation adds to the AI assistant: instructions per dashboard vertical, and ratings of its answers
/// (docs/features/assistant.md). fbmcp-assist reads the instructions with the asking user's token.
/// </summary>
internal static class AssistantEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        RouteGroupBuilder g = api.MapGroup("/assistant").WithTags("Assistant").RequireAuthorization(Policies.Viewer);
        g.MapGet("/prompts", List).WithName("listAssistantPrompts");
        g.MapGet("/prompts/{preset}", Get).WithName("getAssistantPrompt");
        g.MapPut("/prompts/{preset}", Save).WithName("storeAssistantPrompt").RequireAuthorization(Policies.Operator)
            .Produces(StatusCodes.Status412PreconditionFailed);
        g.MapPost("/feedback", AddFeedback).WithName("addAssistantFeedback");
        g.MapGet("/feedback", ListFeedback).WithName("listAssistantFeedback").RequireAuthorization(Policies.Admin);
    }

    /// <summary>Every vertical's instructions and starter questions, in a fixed order. A vertical never saved has version 0.</summary>
    private static async Task<Ok<IReadOnlyList<AssistantPromptDto>>> List(
        ClaimsPrincipal p, IOptions<AccessOptions> access, AssistantPromptService prompts, CancellationToken ct) =>
        TypedResults.Ok<IReadOnlyList<AssistantPromptDto>>([.. (await prompts.ListAsync(ct)).Select(d => Shown(d, access.Value.HidesStaff(p)))]);

    private static AssistantPromptDto Shown(AssistantPromptDocument d, bool hideStaff) =>
        hideStaff ? AssistantPromptDto.From(d) with { UpdatedBy = "" } : AssistantPromptDto.From(d);

    private static async Task<Results<Ok<AssistantPromptDto>, NotFound>> Get(
        string preset, IOptions<AccessOptions> access, AssistantPromptService prompts, HttpContext http, CancellationToken ct)
    {
        if (!AssistantPresets.IsKnown(preset)) return TypedResults.NotFound();
        AssistantPromptDocument doc = await prompts.GetAsync(preset, ct);
        http.Response.Headers.ETag = doc.ETag;
        return TypedResults.Ok(Shown(doc, access.Value.HidesStaff(http.User)));
    }

    /// <summary>
    /// Replaces a vertical's instructions (at most 2,000 characters; empty: none) and starter questions (at most 6 of
    /// 120 characters; null: the shipped ones). Operators and admins. With If-Match, only when unchanged (else 412).
    /// </summary>
    private static async Task<Results<Ok<AssistantPromptDto>, NotFound, ValidationProblem, StatusCodeHttpResult>> Save(
        string preset, [FromBody] SaveAssistantPromptRequest body, [FromHeader(Name = "If-Match")] string? ifMatch,
        ClaimsPrincipal p, AssistantPromptService prompts, PortalActionLog log, HttpContext http, CancellationToken ct)
    {
        if (!AssistantPresets.IsKnown(preset)) return TypedResults.NotFound();
        var errors = new Dictionary<string, string[]>();
        (string instructions, IReadOnlyList<string>? starters) = AssistantPromptService.Check(body.Instructions, body.Starters, errors);
        if (errors.Count > 0) return TypedResults.ValidationProblem(errors);
        PortalUser user = PortalUserClaims.Of(p);
        if (await prompts.SaveAsync(preset, ifMatch, instructions, starters, user.Name, ct) is not { } doc)
        {
            return TypedResults.StatusCode(StatusCodes.Status412PreconditionFailed);
        }
        await log.RecordAsync(user, "assistant.prompt.saved", "assistant-prompt", preset,
            new JsonObject { ["characters"] = instructions.Length, ["starters"] = starters?.Count }, ct);
        http.Response.Headers.ETag = doc.ETag;
        return TypedResults.Ok(AssistantPromptDto.From(doc));
    }

    /// <summary>Rates one answer up or down, with the question, the answer's text and an optional comment.</summary>
    private static async Task<Results<NoContent, ValidationProblem>> AddFeedback(
        [FromBody] AssistantFeedbackInput body, ClaimsPrincipal p, AssistantFeedbackService feedback, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        AssistantFeedbackInput f = AssistantFeedbackService.Check(body, errors);
        if (errors.Count > 0) return TypedResults.ValidationProblem(errors);
        await feedback.AddAsync(PortalUserClaims.Of(p), f, ct);
        return TypedResults.NoContent();
    }

    /// <summary>Ratings, newest first, 25 a page (admins). Filter by rating (up, down) and vertical.</summary>
    private static async Task<Results<Ok<AssistantFeedbackPage>, ValidationProblem>> ListFeedback(
        string? rating, string? preset, int? page, AssistantFeedbackService feedback, CancellationToken ct)
    {
        if (rating is not (null or "up" or "down")) return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["rating"] = ["up or down"] });
        if (preset is not null && !AssistantPresets.IsKnown(preset)) return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["preset"] = ["a known vertical"] });
        return TypedResults.Ok(await feedback.ListAsync(rating, preset, page ?? 1, ct));
    }
}
