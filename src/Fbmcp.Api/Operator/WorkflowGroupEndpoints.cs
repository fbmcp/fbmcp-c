// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using Fbmcp.Api.Auth;
using Fbmcp.Api.Core.WorkflowGroups;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace Fbmcp.Api.Operator;

/// <summary>Each user's named workflow groups for the portal's workflow picker (docs/features/workflow-groups.md).</summary>
internal static class WorkflowGroupEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        RouteGroupBuilder g = api.MapGroup("/workflow-groups").WithTags("Workflow groups").RequireAuthorization(Policies.Viewer);
        g.MapGet("", Get).WithName("getWorkflowGroups");
        g.MapPut("", Save).WithName("storeWorkflowGroups").Produces(StatusCodes.Status412PreconditionFailed);
    }

    /// <summary>The user's groups, in their order. None before the first save.</summary>
    private static async Task<Ok<WorkflowGroupsDto>> Get(ClaimsPrincipal p, WorkflowGroupService groups, HttpContext http, CancellationToken ct)
    {
        WorkflowGroupsDocument doc = await groups.GetAsync(PortalUserClaims.Of(p).Id, ct);
        http.Response.Headers.ETag = doc.ETag;
        return TypedResults.Ok(new WorkflowGroupsDto(doc.Groups, doc.ETag));
    }

    /// <summary>
    /// Replaces all of the user's groups. With If-Match, only when they have not changed since (else 412). A group may
    /// name a workflow that does not exist (yet, or any more): the portal leaves it out.
    /// </summary>
    private static async Task<Results<Ok<WorkflowGroupsDto>, ValidationProblem, StatusCodeHttpResult>> Save(
        [FromBody] SaveWorkflowGroupsRequest body, [FromHeader(Name = "If-Match")] string? ifMatch,
        ClaimsPrincipal p, WorkflowGroupService groups, HttpContext http, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        List<WorkflowGroup> checkedGroups = WorkflowGroupService.Check(body.Groups, errors);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }
        if (await groups.SaveAsync(PortalUserClaims.Of(p).Id, ifMatch, checkedGroups, ct) is not { } doc)
        {
            return TypedResults.StatusCode(StatusCodes.Status412PreconditionFailed);
        }
        http.Response.Headers.ETag = doc.ETag;
        return TypedResults.Ok(new WorkflowGroupsDto(doc.Groups, doc.ETag));
    }
}
