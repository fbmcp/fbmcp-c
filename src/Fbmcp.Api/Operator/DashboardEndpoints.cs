// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using System.Text.Json.Nodes;
using Fbmcp.Api.Auth;
using Fbmcp.Api.Core;
using Fbmcp.Api.Core.Configs;
using Fbmcp.Api.Core.Dashboards;
using Fbmcp.Api.Core.Portal;
using Fbmcp.Auth;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Fbmcp.Api.Operator;

/// <summary>Users' dashboards (own and shared), and the tile spec check (docs/features/dashboards.md).</summary>
internal static class DashboardEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        RouteGroupBuilder d = api.MapGroup("/dashboards").WithTags("Dashboards").RequireAuthorization(Policies.Viewer);
        d.MapGet("", List).WithName("listDashboards");
        d.MapPost("", Create).WithName("createDashboard");
        d.MapGet("/{dashboardId:guid}", Get).WithName("getDashboard");
        d.MapPut("/{dashboardId:guid}", Update).WithName("updateDashboard")
            .Produces(StatusCodes.Status412PreconditionFailed).Produces(StatusCodes.Status403Forbidden);
        d.MapDelete("/{dashboardId:guid}", Delete).WithName("deleteDashboard").Produces(StatusCodes.Status403Forbidden);

        d.MapGet("/{dashboardId:guid}/shares", GetShares).WithName("listDashboardShares").Produces(StatusCodes.Status403Forbidden);
        d.MapPut("/{dashboardId:guid}/shares", SetShares).WithName("storeDashboardShares").Produces(StatusCodes.Status403Forbidden);

        api.MapPost("/tiles/check", CheckTile).WithName("checkTile").WithTags("Dashboards").RequireAuthorization(Policies.Viewer)
            .Accepts<TileSpec>("application/json");
    }

    private static async Task<Ok<IReadOnlyList<DashboardDto>>> List(ClaimsPrincipal p, DashboardService dashboards, CancellationToken ct) =>
        TypedResults.Ok<IReadOnlyList<DashboardDto>>((await dashboards.ListAsync(Owner(p), ct)).Select(d => DashboardDto.From(d, Owner(p))).ToList());

    /// <summary>Who a dashboard is shared with by name. Only the owner reads this: others who can see it get 403.</summary>
    private static async Task<Results<Ok<IReadOnlyList<DashboardShareDto>>, NotFound, StatusCodeHttpResult>> GetShares(
        Guid dashboardId, ClaimsPrincipal p, DashboardService dashboards, CancellationToken ct)
    {
        (SaveOutcome outcome, IReadOnlyList<DashboardShareEntry> shares) = await dashboards.SharesAsync(dashboardId, Owner(p), ct);
        return outcome switch
        {
            SaveOutcome.Saved => TypedResults.Ok<IReadOnlyList<DashboardShareDto>>([.. shares.Select(s => new DashboardShareDto(s.UserId, s.Access, s.Name))]),
            SaveOutcome.Forbidden => TypedResults.StatusCode(StatusCodes.Status403Forbidden),
            _ => TypedResults.NotFound(),
        };
    }

    /// <summary>
    /// Replaces who the dashboard is shared with. Owner only. Each user must have signed in to the portal; access is
    /// "view" or "edit". Someone's edit access lets them change the title, tiles and filters, not share or delete.
    /// </summary>
    private static async Task<Results<Ok<IReadOnlyList<DashboardShareDto>>, NotFound, ValidationProblem, StatusCodeHttpResult>> SetShares(
        Guid dashboardId, [FromBody] SaveSharesRequest body, ClaimsPrincipal p, DashboardService dashboards,
        AuthApiClient auth, PortalActionLog log, CancellationToken ct)
    {
        DashboardShareEntry[] entries = [.. (body.Shares ?? []).Select(s => new DashboardShareEntry(s.UserId ?? "", s.Access ?? ""))];
        Dictionary<string, string> known;
        try
        {
            IReadOnlyList<AuthUserName> users = await auth.UserNamesAsync([.. entries.Select(e => e.UserId)], ct);
            known = users.ToDictionary(u => u.UserId, u => u.UserName, StringComparer.Ordinal);
        }
        catch (AuthServiceException)
        {
            return TypedResults.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
        (SaveOutcome outcome, IReadOnlyList<DashboardShareEntry> shares, string? error) = await dashboards.SetSharesAsync(
            dashboardId, Owner(p), entries, known, ct);
        switch (outcome)
        {
            case SaveOutcome.Saved:
                await log.RecordAsync(PortalUserClaims.Of(p), "dashboard.shared", "dashboard", dashboardId.ToString(),
                    new JsonObject { ["shares"] = new JsonArray([.. shares.Select(s => (JsonNode)new JsonObject { ["userId"] = s.UserId, ["access"] = s.Access })]) }, ct);
                return TypedResults.Ok<IReadOnlyList<DashboardShareDto>>([.. shares.Select(s => new DashboardShareDto(s.UserId, s.Access, s.Name))]);
            case SaveOutcome.Forbidden:
                return TypedResults.StatusCode(StatusCodes.Status403Forbidden);
            case SaveOutcome.Invalid:
                return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["shares"] = [error ?? "invalid"] });
            default:
                return TypedResults.NotFound();
        }
    }

    private static async Task<Results<Ok<DashboardDto>, NotFound>> Get(Guid dashboardId, ClaimsPrincipal p, DashboardService dashboards, HttpContext http, CancellationToken ct)
    {
        if (await dashboards.GetAsync(dashboardId, Owner(p), ct) is not { } doc)
        {
            return TypedResults.NotFound();
        }
        http.Response.Headers.ETag = doc.ETag;
        return TypedResults.Ok(DashboardDto.From(doc, Owner(p)));
    }

    private static async Task<Results<Created<DashboardDto>, ValidationProblem, Conflict>> Create(
        [FromBody] SaveDashboardRequest body, ClaimsPrincipal p, DashboardService dashboards, IOptions<AccessOptions> access, HttpContext http, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        (string title, List<DashboardTile> tiles) = DashboardService.Check(body.Title, body.Tiles, errors);
        DashboardFilters? filters = DashboardService.CheckFilters(body.Filters, errors);
        string? folder = DashboardService.CheckFolder(body.Folder, errors);
        DashboardService.CheckVisibility(body.Visibility, access.Value, errors);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }
        (SaveOutcome outcome, DashboardDocument? doc) = await dashboards.CreateAsync(
            Owner(p), OwnerName(p), title, tiles, new DashboardExtras(filters, body.Visibility ?? DashboardVisibility.Private, folder), ct);
        if (outcome == SaveOutcome.TooMany)
        {
            return TypedResults.Conflict();
        }
        http.Response.Headers.ETag = doc!.ETag;
        return TypedResults.Created($"/api/v1/dashboards/{doc.Id}", DashboardDto.From(doc, Owner(p)));
    }

    /// <summary>
    /// Replaces the title, tiles, filters and visibility. With If-Match, only when the dashboard has not changed since
    /// (else 412). The owner changes everything; a user with edit access changes the title, tiles and filters. A dashboard
    /// someone can only read is a 403; one they cannot read a 404.
    /// </summary>
    private static async Task<Results<Ok<DashboardDto>, ValidationProblem, NotFound, StatusCodeHttpResult>> Update(
        Guid dashboardId, [FromBody] SaveDashboardRequest body, [FromHeader(Name = "If-Match")] string? ifMatch,
        ClaimsPrincipal p, DashboardService dashboards, IOptions<AccessOptions> access, HttpContext http, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        (string title, List<DashboardTile> tiles) = DashboardService.Check(body.Title, body.Tiles, errors);
        DashboardFilters? filters = DashboardService.CheckFilters(body.Filters, errors);
        string? folder = DashboardService.CheckFolder(body.Folder, errors);
        DashboardService.CheckVisibility(body.Visibility, access.Value, errors);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }
        (SaveOutcome outcome, DashboardDocument? doc) = await dashboards.UpdateAsync(
            dashboardId, Owner(p), OwnerName(p), ifMatch, title, tiles, new DashboardExtras(filters, body.Visibility ?? DashboardVisibility.Private, folder), ct);
        switch (outcome)
        {
            case SaveOutcome.Saved:
                http.Response.Headers.ETag = doc!.ETag;
                return TypedResults.Ok(DashboardDto.From(doc, Owner(p)));
            case SaveOutcome.NotFound:
                return TypedResults.NotFound();
            case SaveOutcome.Forbidden:
                return TypedResults.StatusCode(StatusCodes.Status403Forbidden);
            default:
                return TypedResults.StatusCode(StatusCodes.Status412PreconditionFailed);
        }
    }

    /// <summary>Deletes one of the user's dashboards. Another user's dashboard that they can read is a 403.</summary>
    private static async Task<Results<NoContent, NotFound, StatusCodeHttpResult>> Delete(
        Guid dashboardId, ClaimsPrincipal p, DashboardService dashboards, CancellationToken ct) =>
        await dashboards.DeleteAsync(dashboardId, Owner(p), ct) switch
        {
            SaveOutcome.Saved => TypedResults.NoContent(),
            SaveOutcome.Forbidden => TypedResults.StatusCode(StatusCodes.Status403Forbidden),
            _ => TypedResults.NotFound(),
        };

    /// <summary>
    /// Checks one tile spec and returns it with its defaults. A 400 names each wrong field and says what it takes,
    /// so fbmcp-assist can give it back to the model to fix. Nothing is stored.
    /// </summary>
    /// <remarks>The body is read here, not bound, so a wrong field becomes a field error and not a bare 400.</remarks>
    private static async Task<Results<Ok<TileSpec>, ValidationProblem>> CheckTile(HttpContext http, Datasets datasets, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        JsonNode? body;
        try
        {
            body = await JsonNode.ParseAsync(http.Request.Body, cancellationToken: ct);
        }
        catch (System.Text.Json.JsonException)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { [""] = ["not JSON"] });
        }
        TileSpec? spec = TileSpecs.Parse(body, "", errors);
        TileSpec? result = spec is null ? null : TileSpecs.Check(spec, "", errors);
        // A measures tile must read fields its workflow has, or it would draw "no rows": say where the field is.
        if (result is not null && errors.Count == 0 && TileSpecs.IsMeasureKind(result.Kind))
        {
            TileFields.Check(result, await datasets.OfAsync(null, ct), errors);
        }
        return errors.Count > 0 ? TypedResults.ValidationProblem(errors) : TypedResults.Ok(result!);
    }

    private static string Owner(ClaimsPrincipal p) => PortalUserClaims.Of(p).Id;

    private static string OwnerName(ClaimsPrincipal p)
    {
        string name = PortalUserClaims.Of(p).Name;
        return name.Length > 256 ? name[..256] : name;
    }
}
