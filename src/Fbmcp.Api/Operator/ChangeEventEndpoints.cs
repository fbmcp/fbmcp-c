// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fbmcp.Api.Auth;
using Fbmcp.Api.Core.Alerts;
using Fbmcp.Api.Core.Portal;
using Fbmcp.Api.Data;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace Fbmcp.Api.Operator;

internal sealed record ChangeEventDto(
    string Id,
    string Workspace,
    DateTimeOffset Ts,
    string Kind,
    string Title,
    string? Version,
    string? Actor,
    string? Url,
    IReadOnlyList<string> WorkflowIds,
    string? Entity,
    JsonNode? Metadata,
    DateTimeOffset CreatedAt)
{
    internal static ChangeEventDto From(ChangeEvent c)
    {
        JsonNode? meta = null;
        if (!string.IsNullOrWhiteSpace(c.Metadata))
        {
            try { meta = JsonNode.Parse(c.Metadata); }
            catch (JsonException) { }
        }
        return new(
            c.Id, c.Workspace, c.Ts, c.Kind, c.Title, c.Version, c.Actor, c.Url,
            AlertStateMachine.ParseStringList(c.WorkflowIds), c.Entity, meta, c.CreatedAt);
    }
}

internal sealed record CreateChangeEventRequest(
    string Workspace,
    DateTimeOffset? Ts,
    string Kind,
    string Title,
    string? Version,
    string? Actor,
    string? Url,
    IReadOnlyList<string>? WorkflowIds,
    string? Entity,
    JsonObject? Metadata);

/// <summary>Operator endpoints for deployment, config-change, and annotation markers overlaid on timelines.</summary>
internal static class ChangeEventEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        RouteGroupBuilder g = api.MapGroup("/events/changes").WithTags("Change events");
        g.MapGet("", List).WithName("listChangeEvents").RequireAuthorization(Policies.Viewer);
        g.MapPost("", Create).WithName("createChangeEvent").RequireAuthorization(Policies.Operator);
        g.MapDelete("/{id}", Delete).WithName("deleteChangeEvent").RequireAuthorization(Policies.Operator);
    }

    private static async Task<Ok<IReadOnlyList<ChangeEventDto>>> List(
        string? workspace, DateTimeOffset? from, DateTimeOffset? to, string? workflowId, string? entity, string? kind,
        AlertService svc, CancellationToken ct)
    {
        IReadOnlyList<ChangeEvent> rows = await svc.ListChangeEventsAsync(workspace, from, to, workflowId, entity, kind, ct);
        return TypedResults.Ok<IReadOnlyList<ChangeEventDto>>([.. rows.Select(ChangeEventDto.From)]);
    }

    private static async Task<Results<Created<ChangeEventDto>, ValidationProblem>> Create(
        [FromBody] CreateChangeEventRequest body, ClaimsPrincipal principal, AlertService svc, PortalActionLog log, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(body.Workspace)) errors["workspace"] = ["Workspace is required."];
        if (string.IsNullOrWhiteSpace(body.Title)) errors["title"] = ["Title is required."];
        string kind = (body.Kind ?? "").Trim().ToLowerInvariant();
        if (!ChangeEventKinds.All.Contains(kind))
            errors["kind"] = [$"Kind must be one of: {string.Join(", ", ChangeEventKinds.All)}."];
        if (errors.Count > 0) return TypedResults.ValidationProblem(errors);

        PortalUser user = PortalUserClaims.Of(principal);
        ChangeEvent created = await svc.CreateChangeEventAsync(
            new(body.Workspace, body.Ts, kind, body.Title, body.Version, body.Actor, body.Url, body.WorkflowIds, body.Entity, body.Metadata),
            user.Name, ct);
        await log.RecordAsync(user, "change-event.created", "change-event", created.Id, null, ct);
        return TypedResults.Created($"/api/v1/events/changes/{created.Id}", ChangeEventDto.From(created));
    }

    private static async Task<Results<NoContent, NotFound>> Delete(
        string id, ClaimsPrincipal principal, AlertService svc, PortalActionLog log, CancellationToken ct)
    {
        if (!await svc.DeleteChangeEventAsync(id, ct)) return TypedResults.NotFound();
        await log.RecordAsync(PortalUserClaims.Of(principal), "change-event.deleted", "change-event", id, null, ct);
        return TypedResults.NoContent();
    }
}
