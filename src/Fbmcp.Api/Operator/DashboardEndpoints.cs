// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using System.Text.Json.Nodes;
using Fbmcp.Api.Auth;
using Fbmcp.Api.Core.Dashboards;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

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

        api.MapPost("/tiles/check", CheckTile).WithName("checkTile").WithTags("Dashboards").RequireAuthorization(Policies.Viewer)
            .Accepts<TileSpec>("application/json");
    }

    private static async Task<Ok<IReadOnlyList<DashboardDto>>> List(ClaimsPrincipal p, DashboardService dashboards, CancellationToken ct) =>
        TypedResults.Ok<IReadOnlyList<DashboardDto>>((await dashboards.ListAsync(Owner(p), ct)).Select(d => DashboardDto.From(d, Owner(p))).ToList());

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
        [FromBody] SaveDashboardRequest body, ClaimsPrincipal p, DashboardService dashboards, HttpContext http, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        (string title, List<DashboardTile> tiles) = DashboardService.Check(body.Title, body.Tiles, errors);
        DashboardFilters? filters = DashboardService.CheckFilters(body.Filters, errors);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }
        (SaveOutcome outcome, DashboardDocument? doc) = await dashboards.CreateAsync(
            Owner(p), OwnerName(p), title, tiles, new DashboardExtras(filters, body.Visibility ?? DashboardVisibility.Private), ct);
        if (outcome == SaveOutcome.TooMany)
        {
            return TypedResults.Conflict();
        }
        http.Response.Headers.ETag = doc!.ETag;
        return TypedResults.Created($"/api/v1/dashboards/{doc.Id}", DashboardDto.From(doc, Owner(p)));
    }

    /// <summary>
    /// Replaces the title, tiles, filters and visibility. With If-Match, only when the dashboard has not changed since
    /// (else 412). Another user's shared dashboard is a 403; a private one a 404.
    /// </summary>
    private static async Task<Results<Ok<DashboardDto>, ValidationProblem, NotFound, StatusCodeHttpResult>> Update(
        Guid dashboardId, [FromBody] SaveDashboardRequest body, [FromHeader(Name = "If-Match")] string? ifMatch,
        ClaimsPrincipal p, DashboardService dashboards, HttpContext http, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        (string title, List<DashboardTile> tiles) = DashboardService.Check(body.Title, body.Tiles, errors);
        DashboardFilters? filters = DashboardService.CheckFilters(body.Filters, errors);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }
        (SaveOutcome outcome, DashboardDocument? doc) = await dashboards.UpdateAsync(
            dashboardId, Owner(p), OwnerName(p), ifMatch, title, tiles, new DashboardExtras(filters, body.Visibility ?? DashboardVisibility.Private), ct);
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

    /// <summary>Deletes one of the user's dashboards. Another user's shared dashboard is a 403.</summary>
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
    private static async Task<Results<Ok<TileSpec>, ValidationProblem>> CheckTile(HttpContext http, CancellationToken ct)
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
        return errors.Count > 0 ? TypedResults.ValidationProblem(errors) : TypedResults.Ok(result!);
    }

    private static string Owner(ClaimsPrincipal p) => KeycloakSetup.User(p).Id;

    private static string OwnerName(ClaimsPrincipal p)
    {
        string name = KeycloakSetup.User(p).Name;
        return name.Length > 256 ? name[..256] : name;
    }
}
