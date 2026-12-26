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

internal sealed record AlertInstanceDto(
    string Id,
    string Fingerprint,
    string Workspace,
    string? WorkflowId,
    string Kind,
    string SignalKey,
    string? Entity,
    string Title,
    string Summary,
    string Severity,
    string State,
    DateTimeOffset FirstSeenAt,
    DateTimeOffset? FiringSince,
    DateTimeOffset LastEvaluatedAt,
    DateTimeOffset? AcknowledgedAt,
    string? AcknowledgedBy,
    DateTimeOffset? ResolvedAt,
    string? ResolvedBy,
    string? SilencedBy,
    string? IncidentId,
    string? IncidentKey,
    DateTimeOffset? LastNotifiedAt,
    JsonNode? Snapshot,
    DateTimeOffset UpdatedAt)
{
    internal static AlertInstanceDto From(AlertInstance a) => new(
        a.Id, a.Fingerprint, a.Workspace, a.WorkflowId, a.Kind, a.SignalKey, a.Entity,
        a.Title, a.Summary, a.Severity, a.State, a.FirstSeenAt, a.FiringSince, a.LastEvaluatedAt,
        a.AcknowledgedAt, a.AcknowledgedBy, a.ResolvedAt, a.ResolvedBy, a.SilencedBy,
        a.IncidentId, a.IncidentKey, a.LastNotifiedAt, TryParse(a.Snapshot), a.UpdatedAt);

    private static JsonNode? TryParse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonNode.Parse(json); }
        catch (JsonException) { return null; }
    }
}

internal sealed record AlertTransitionDto(long Id, string? FromState, string ToState, string Actor, string? Note, DateTimeOffset At)
{
    internal static AlertTransitionDto From(AlertTransition t) => new(t.Id, t.FromState, t.ToState, t.Actor, t.Note, t.At);
}

internal sealed record NotificationDeliveryDto(long Id, string ChannelId, string ChannelName, string ChannelKind, string Status, string? Error, int LatencyMs, DateTimeOffset At)
{
    internal static NotificationDeliveryDto From(NotificationDelivery d) => new(d.Id, d.ChannelId, d.ChannelName, d.ChannelKind, d.Status, d.Error, d.LatencyMs, d.At);
}

internal sealed record AlertDetailDto(
    AlertInstanceDto Alert,
    IReadOnlyList<AlertTransitionDto> Transitions,
    IReadOnlyList<NotificationDeliveryDto> Deliveries);

internal sealed record AlertWorkspaceSummaryDto(
    string Workspace,
    int FiringCritical,
    int FiringWarning,
    int FiringInfo,
    int Pending,
    int Acknowledged,
    int Silenced);

internal sealed record AlertActionRequest(string? Note);

internal sealed record AlertSilenceDto(
    string Id,
    string? Workspace,
    IReadOnlyList<string> WorkflowIds,
    IReadOnlyList<string> Entities,
    IReadOnlyList<string> RuleNames,
    IReadOnlyList<string> Severities,
    string Comment,
    DateTimeOffset StartsAt,
    DateTimeOffset EndsAt,
    string CreatedBy,
    DateTimeOffset CreatedAt)
{
    internal static AlertSilenceDto From(AlertSilence s) => new(
        s.Id, s.Workspace,
        AlertStateMachine.ParseStringList(s.WorkflowIds),
        AlertStateMachine.ParseStringList(s.Entities),
        AlertStateMachine.ParseStringList(s.RuleNames),
        AlertStateMachine.ParseStringList(s.Severities),
        s.Comment, s.StartsAt, s.EndsAt, s.CreatedBy, s.CreatedAt);
}

internal sealed record CreateSilenceRequest(
    string? Workspace,
    IReadOnlyList<string>? WorkflowIds,
    IReadOnlyList<string>? Entities,
    IReadOnlyList<string>? RuleNames,
    IReadOnlyList<string>? Severities,
    string Comment,
    DateTimeOffset StartsAt,
    DateTimeOffset EndsAt);

internal sealed record NotificationChannelDto(
    string Id,
    string Name,
    string Kind,
    bool Enabled,
    JsonObject Config,
    string? SecretHint,
    string CreatedBy,
    DateTimeOffset UpdatedAt)
{
    internal static NotificationChannelDto From(NotificationChannel c)
    {
        JsonObject cfg;
        try { cfg = JsonNode.Parse(c.Config) as JsonObject ?? new JsonObject(); }
        catch (JsonException) { cfg = new JsonObject(); }
        return new(c.Id, c.Name, c.Kind, c.Enabled, cfg, c.SecretHint, c.CreatedBy, c.UpdatedAt);
    }
}

internal sealed record SaveNotificationChannelRequest(
    string Name,
    string Kind,
    bool Enabled,
    JsonObject? Config,
    string? Secret);

internal sealed record NotificationTestResultDto(bool Ok, int LatencyMs, string? Error);

internal sealed record NotificationRouteDto(
    string Id,
    string Name,
    bool Enabled,
    string? Workspace,
    IReadOnlyList<string> WorkflowIds,
    IReadOnlyList<string> Severities,
    IReadOnlyList<string> ChannelIds,
    bool AutoCreateIncident,
    bool AutoResolveIncident,
    int RepeatIntervalMin,
    int GroupWaitSec)
{
    internal static NotificationRouteDto From(NotificationRoute r) => new(
        r.Id, r.Name, r.Enabled, r.Workspace,
        AlertStateMachine.ParseStringList(r.WorkflowIds),
        AlertStateMachine.ParseStringList(r.Severities),
        AlertStateMachine.ParseStringList(r.ChannelIds),
        r.AutoCreateIncident, r.AutoResolveIncident, r.RepeatIntervalMin, r.GroupWaitSec);
}

internal sealed record NotificationRoutesResponseDto(IReadOnlyList<NotificationRouteDto> Routes, string ETag);

internal sealed record ReplaceNotificationRoutesRequest(IReadOnlyList<NotificationRouteInput> Routes);

internal sealed record NotificationRouteInput(
    string? Id,
    string Name,
    bool Enabled,
    string? Workspace,
    IReadOnlyList<string>? WorkflowIds,
    IReadOnlyList<string>? Severities,
    IReadOnlyList<string>? ChannelIds,
    bool AutoCreateIncident,
    bool AutoResolveIncident,
    int RepeatIntervalMin = 60,
    int GroupWaitSec = 60);

/// <summary>Operator endpoints for server-evaluated alerts, silences, and notification routing.</summary>
internal static class AlertEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        RouteGroupBuilder alerts = api.MapGroup("/alerts").WithTags("Alerts");
        alerts.MapGet("", ListAlerts).WithName("listAlerts").RequireAuthorization(Policies.Viewer);
        alerts.MapGet("/summary", GetSummary).WithName("getAlertSummary").RequireAuthorization(Policies.Viewer);
        alerts.MapGet("/{id}", GetAlert).WithName("getAlert").RequireAuthorization(Policies.Viewer);
        alerts.MapPost("/{id}/acknowledge", Acknowledge).WithName("acknowledgeAlert").RequireAuthorization(Policies.Operator);
        alerts.MapPost("/{id}/resolve", Resolve).WithName("resolveAlert").RequireAuthorization(Policies.Operator);

        RouteGroupBuilder silences = api.MapGroup("/silences").WithTags("Alerts");
        silences.MapGet("", ListSilences).WithName("listSilences").RequireAuthorization(Policies.Viewer);
        silences.MapPost("", CreateSilence).WithName("createSilence").RequireAuthorization(Policies.Operator);
        silences.MapDelete("/{id}", DeleteSilence).WithName("deleteSilence").RequireAuthorization(Policies.Operator);

        RouteGroupBuilder notif = api.MapGroup("/notifications").WithTags("Notifications");
        notif.MapGet("/channels", ListChannels).WithName("listNotificationChannels").RequireAuthorization(Policies.Operator);
        notif.MapPost("/channels", CreateChannel).WithName("createNotificationChannel").RequireAuthorization(Policies.Admin);
        notif.MapPut("/channels/{id}", UpdateChannel).WithName("updateNotificationChannel").RequireAuthorization(Policies.Admin);
        notif.MapDelete("/channels/{id}", DeleteChannel).WithName("deleteNotificationChannel").RequireAuthorization(Policies.Admin);
        notif.MapPost("/channels/{id}/test", TestChannel).WithName("testNotificationChannel").RequireAuthorization(Policies.Admin);
        notif.MapGet("/routes", ListRoutes).WithName("listNotificationRoutes").RequireAuthorization(Policies.Operator);
        notif.MapPut("/routes", ReplaceRoutes).WithName("replaceNotificationRoutes")
            .Produces(StatusCodes.Status412PreconditionFailed).RequireAuthorization(Policies.Admin);
    }

    private static async Task<Ok<IReadOnlyList<AlertInstanceDto>>> ListAlerts(
        string? workspace, string? state, string? severity, string? entity, string? workflowId, string? q, int? limit,
        AlertService svc, CancellationToken ct)
    {
        IReadOnlyList<AlertInstance> rows = await svc.ListAlertsAsync(new(workspace, state, severity, entity, workflowId, q, limit ?? 200), ct);
        return TypedResults.Ok<IReadOnlyList<AlertInstanceDto>>([.. rows.Select(AlertInstanceDto.From)]);
    }

    private static async Task<Ok<IReadOnlyList<AlertWorkspaceSummaryDto>>> GetSummary(
        string? workspace, AlertService svc, CancellationToken ct)
    {
        IReadOnlyList<AlertWorkspaceSummary> rows = await svc.SummaryAsync(workspace, ct);
        return TypedResults.Ok<IReadOnlyList<AlertWorkspaceSummaryDto>>([.. rows.Select(r =>
            new AlertWorkspaceSummaryDto(r.Workspace, r.FiringCritical, r.FiringWarning, r.FiringInfo, r.Pending, r.Acknowledged, r.Silenced))]);
    }

    private static async Task<Results<Ok<AlertDetailDto>, NotFound>> GetAlert(string id, AlertService svc, CancellationToken ct)
    {
        if (await svc.GetAlertAsync(id, ct) is not { } rec) return TypedResults.NotFound();
        return TypedResults.Ok(new AlertDetailDto(
            AlertInstanceDto.From(rec.Alert),
            [.. rec.Transitions.Select(AlertTransitionDto.From)],
            [.. rec.Deliveries.Select(NotificationDeliveryDto.From)]));
    }

    private static async Task<Results<Ok<AlertInstanceDto>, NotFound>> Acknowledge(
        string id, [FromBody] AlertActionRequest? body, ClaimsPrincipal principal, AlertService svc, PortalActionLog log, CancellationToken ct)
    {
        PortalUser user = PortalUserClaims.Of(principal);
        if (await svc.AcknowledgeAsync(id, user.Name, body?.Note, ct) is not { } alert) return TypedResults.NotFound();
        await log.RecordAsync(user, "alert.acknowledged", "alert", id, null, ct);
        return TypedResults.Ok(AlertInstanceDto.From(alert));
    }

    private static async Task<Results<Ok<AlertInstanceDto>, NotFound>> Resolve(
        string id, [FromBody] AlertActionRequest? body, ClaimsPrincipal principal, AlertService svc, PortalActionLog log, CancellationToken ct)
    {
        PortalUser user = PortalUserClaims.Of(principal);
        if (await svc.ResolveAsync(id, user.Name, body?.Note, ct) is not { } alert) return TypedResults.NotFound();
        await log.RecordAsync(user, "alert.resolved", "alert", id, null, ct);
        return TypedResults.Ok(AlertInstanceDto.From(alert));
    }

    private static async Task<Ok<IReadOnlyList<AlertSilenceDto>>> ListSilences(bool? includeExpired, AlertService svc, CancellationToken ct)
    {
        IReadOnlyList<AlertSilence> rows = await svc.ListSilencesAsync(includeExpired ?? false, ct);
        return TypedResults.Ok<IReadOnlyList<AlertSilenceDto>>([.. rows.Select(AlertSilenceDto.From)]);
    }

    private static async Task<Results<Created<AlertSilenceDto>, ValidationProblem>> CreateSilence(
        [FromBody] CreateSilenceRequest body, ClaimsPrincipal principal, AlertService svc, PortalActionLog log, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(body.Comment)) errors["comment"] = ["Comment is required."];
        if (body.EndsAt <= body.StartsAt) errors["endsAt"] = ["End time must be after start time."];
        if (errors.Count > 0) return TypedResults.ValidationProblem(errors);

        PortalUser user = PortalUserClaims.Of(principal);
        AlertSilence created = await svc.CreateSilenceAsync(
            new(body.Workspace, body.WorkflowIds, body.Entities, body.RuleNames, body.Severities, body.Comment, body.StartsAt, body.EndsAt),
            user.Name, ct);
        await log.RecordAsync(user, "silence.created", "silence", created.Id, null, ct);
        return TypedResults.Created($"/api/v1/silences/{created.Id}", AlertSilenceDto.From(created));
    }

    private static async Task<Results<NoContent, NotFound>> DeleteSilence(
        string id, ClaimsPrincipal principal, AlertService svc, PortalActionLog log, CancellationToken ct)
    {
        if (!await svc.DeleteSilenceAsync(id, ct)) return TypedResults.NotFound();
        await log.RecordAsync(PortalUserClaims.Of(principal), "silence.deleted", "silence", id, null, ct);
        return TypedResults.NoContent();
    }

    private static async Task<Ok<IReadOnlyList<NotificationChannelDto>>> ListChannels(AlertService svc, CancellationToken ct)
    {
        IReadOnlyList<NotificationChannel> rows = await svc.ListChannelsAsync(ct);
        return TypedResults.Ok<IReadOnlyList<NotificationChannelDto>>([.. rows.Select(NotificationChannelDto.From)]);
    }

    private static async Task<Results<Created<NotificationChannelDto>, ValidationProblem>> CreateChannel(
        [FromBody] SaveNotificationChannelRequest body, ClaimsPrincipal principal, AlertService svc, PortalActionLog log, CancellationToken ct)
    {
        Dictionary<string, string[]> errors = ValidateChannel(body);
        if (errors.Count > 0) return TypedResults.ValidationProblem(errors);
        PortalUser user = PortalUserClaims.Of(principal);
        NotificationChannel ch = await svc.CreateChannelAsync(new(body.Name, body.Kind, body.Enabled, body.Config, body.Secret), user.Name, ct);
        await log.RecordAsync(user, "notification-channel.created", "notification-channel", ch.Id, null, ct);
        return TypedResults.Created($"/api/v1/notifications/channels/{ch.Id}", NotificationChannelDto.From(ch));
    }

    private static async Task<Results<Ok<NotificationChannelDto>, NotFound, ValidationProblem>> UpdateChannel(
        string id, [FromBody] SaveNotificationChannelRequest body, ClaimsPrincipal principal, AlertService svc, PortalActionLog log, CancellationToken ct)
    {
        Dictionary<string, string[]> errors = ValidateChannel(body);
        if (errors.Count > 0) return TypedResults.ValidationProblem(errors);
        if (await svc.UpdateChannelAsync(id, new(body.Name, body.Kind, body.Enabled, body.Config, body.Secret), ct) is not { } ch)
            return TypedResults.NotFound();
        await log.RecordAsync(PortalUserClaims.Of(principal), "notification-channel.updated", "notification-channel", id, null, ct);
        return TypedResults.Ok(NotificationChannelDto.From(ch));
    }

    private static async Task<Results<NoContent, NotFound>> DeleteChannel(
        string id, ClaimsPrincipal principal, AlertService svc, PortalActionLog log, CancellationToken ct)
    {
        if (!await svc.DeleteChannelAsync(id, ct)) return TypedResults.NotFound();
        await log.RecordAsync(PortalUserClaims.Of(principal), "notification-channel.deleted", "notification-channel", id, null, ct);
        return TypedResults.NoContent();
    }

    private static async Task<Results<Ok<NotificationTestResultDto>, NotFound>> TestChannel(string id, AlertService svc, CancellationToken ct)
    {
        if (await svc.TestChannelAsync(id, ct) is not { } res) return TypedResults.NotFound();
        return TypedResults.Ok(new NotificationTestResultDto(res.Ok, res.LatencyMs, res.Error));
    }

    private static async Task<Ok<NotificationRoutesResponseDto>> ListRoutes(AlertService svc, HttpContext http, CancellationToken ct)
    {
        RoutesDocument doc = await svc.ListRoutesAsync(ct);
        http.Response.Headers.ETag = doc.ETag;
        return TypedResults.Ok(new NotificationRoutesResponseDto([.. doc.Routes.Select(NotificationRouteDto.From)], doc.ETag));
    }

    private static async Task<Results<Ok<NotificationRoutesResponseDto>, ValidationProblem, StatusCodeHttpResult>> ReplaceRoutes(
        [FromBody] ReplaceNotificationRoutesRequest body, [FromHeader(Name = "If-Match")] string? ifMatch,
        ClaimsPrincipal principal, AlertService svc, PortalActionLog log, HttpContext http, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        IReadOnlyList<NotificationRouteInput> items = body.Routes ?? [];
        for (int i = 0; i < items.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(items[i].Name)) errors[$"routes[{i}].name"] = ["Name is required."];
        }
        if (errors.Count > 0) return TypedResults.ValidationProblem(errors);

        List<SaveRouteItem> mapped = [.. items.Select(r => new SaveRouteItem(
            r.Id, r.Name, r.Enabled, r.Workspace, r.WorkflowIds, r.Severities, r.ChannelIds,
            r.AutoCreateIncident, r.AutoResolveIncident, r.RepeatIntervalMin, r.GroupWaitSec))];
        if (await svc.ReplaceRoutesAsync(ifMatch, mapped, ct) is not { } doc)
            return TypedResults.StatusCode(StatusCodes.Status412PreconditionFailed);

        await log.RecordAsync(PortalUserClaims.Of(principal), "notification-routes.stored", "notifications", "routes", null, ct);
        http.Response.Headers.ETag = doc.ETag;
        return TypedResults.Ok(new NotificationRoutesResponseDto([.. doc.Routes.Select(NotificationRouteDto.From)], doc.ETag));
    }

    private static Dictionary<string, string[]> ValidateChannel(SaveNotificationChannelRequest body)
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(body.Name)) errors["name"] = ["Name is required."];
        string kind = (body.Kind ?? "").Trim().ToLowerInvariant();
        if (!NotificationChannelKinds.All.Contains(kind))
            errors["kind"] = [$"Kind must be one of: {string.Join(", ", NotificationChannelKinds.All)}."];
        return errors;
    }
}
