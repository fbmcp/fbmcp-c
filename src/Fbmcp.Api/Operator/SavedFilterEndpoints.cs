// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using Fbmcp.Api.Auth;
using Fbmcp.Api.Core.SavedFilters;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace Fbmcp.Api.Operator;

/// <summary>Each user's saved filters for the portal's top filter bar (docs/features/saved-filters.md).</summary>
internal static class SavedFilterEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        RouteGroupBuilder g = api.MapGroup("/saved-filters").WithTags("Saved filters").RequireAuthorization(Policies.Viewer);
        g.MapGet("", Get).WithName("getSavedFilters");
        g.MapPut("", Save).WithName("storeSavedFilters").Produces(StatusCodes.Status412PreconditionFailed);
    }

    private static async Task<Ok<SavedFiltersDto>> Get(ClaimsPrincipal p, SavedFilterService filters, HttpContext http, CancellationToken ct)
    {
        SavedFiltersDocument doc = await filters.GetAsync(PortalUserClaims.Of(p).Id, ct);
        http.Response.Headers.ETag = doc.ETag;
        return TypedResults.Ok(new SavedFiltersDto(doc.Filters, doc.ETag));
    }

    /// <summary>Replaces all of the user's filters. With If-Match, only when they have not changed since (else 412).</summary>
    private static async Task<Results<Ok<SavedFiltersDto>, ValidationProblem, StatusCodeHttpResult>> Save(
        [FromBody] SaveSavedFiltersRequest body, [FromHeader(Name = "If-Match")] string? ifMatch,
        ClaimsPrincipal p, SavedFilterService filters, HttpContext http, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        List<SavedFilter> checkedFilters = SavedFilterService.Check(body.Filters, errors);
        if (errors.Count > 0) return TypedResults.ValidationProblem(errors);
        if (await filters.SaveAsync(PortalUserClaims.Of(p).Id, ifMatch, checkedFilters, ct) is not { } doc)
        {
            return TypedResults.StatusCode(StatusCodes.Status412PreconditionFailed);
        }
        http.Response.Headers.ETag = doc.ETag;
        return TypedResults.Ok(new SavedFiltersDto(doc.Filters, doc.ETag));
    }
}
