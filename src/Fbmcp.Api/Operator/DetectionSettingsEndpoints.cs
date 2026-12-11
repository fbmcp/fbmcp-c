// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using System.Text.Json.Nodes;
using Fbmcp.Api.Auth;
using Fbmcp.Api.Core.Portal;
using Fbmcp.Api.Core.Settings;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace Fbmcp.Api.Operator;

/// <summary>The portal-wide detection settings (docs/features/detection-settings.md): read by all, changed by operators and admins.</summary>
internal static class DetectionSettingsEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        RouteGroupBuilder g = api.MapGroup("/settings/detection").WithTags("Settings");
        g.MapGet("", Get).WithName("getDetectionSettings").RequireAuthorization(Policies.Viewer);
        g.MapPut("", Save).WithName("storeDetectionSettings").Produces(StatusCodes.Status412PreconditionFailed).RequireAuthorization(Policies.Operator);
    }

    private static async Task<Ok<DetectionSettingsDto>> Get(DetectionSettingsService settings, HttpContext http, CancellationToken ct)
    {
        DetectionSettingsDocument doc = await settings.GetAsync(ct);
        http.Response.Headers.ETag = doc.ETag;
        return TypedResults.Ok(new DetectionSettingsDto(doc.Values, DetectionSettingsService.Defaults, doc.ETag));
    }

    /// <summary>Replaces the overrides. With If-Match, only when they have not changed since (else 412).</summary>
    private static async Task<Results<Ok<DetectionSettingsDto>, ValidationProblem, StatusCodeHttpResult>> Save(
        [FromBody] SaveDetectionSettingsRequest body, [FromHeader(Name = "If-Match")] string? ifMatch, ClaimsPrincipal principal,
        DetectionSettingsService settings, PortalActionLog log, HttpContext http, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        Dictionary<string, double> values = DetectionSettingsService.Check(body.Values, errors);
        if (errors.Count > 0) return TypedResults.ValidationProblem(errors);
        PortalUser user = PortalUserClaims.Of(principal);
        if (await settings.SaveAsync(ifMatch, values, user.Name, ct) is not { } doc)
        {
            return TypedResults.StatusCode(StatusCodes.Status412PreconditionFailed);
        }
        await log.RecordAsync(user, "detection-settings.stored", "settings", "detection", new JsonObject { ["values"] = body.Values?.DeepClone() }, ct);
        http.Response.Headers.ETag = doc.ETag;
        return TypedResults.Ok(new DetectionSettingsDto(doc.Values, DetectionSettingsService.Defaults, doc.ETag));
    }
}
