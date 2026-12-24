// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using Fbmcp.Api.Auth;
using Fbmcp.Api.Core.Dashboards;
using Fbmcp.Api.Core.Portal;
using Fbmcp.Api.Core.ReportDocuments;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace Fbmcp.Api.Operator;

/// <summary>
/// Users' reports: headings, text, charts, tables and KPI rows the portal exports as DOCX or PDF
/// (docs/features/report-documents.md). Not to be confused with <c>/reports</c>, which computes a date-range report.
/// </summary>
internal static class ReportDocumentEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        RouteGroupBuilder r = api.MapGroup("/report-documents").WithTags("Report documents").RequireAuthorization(Policies.Viewer);
        r.MapGet("", List).WithName("listReportDocuments");
        r.MapPost("", Create).WithName("createReportDocument");
        r.MapGet("/{reportId:guid}", Get).WithName("getReportDocument");
        r.MapPut("/{reportId:guid}", Update).WithName("updateReportDocument")
            .Produces(StatusCodes.Status412PreconditionFailed).Produces(StatusCodes.Status403Forbidden);
        r.MapDelete("/{reportId:guid}", Delete).WithName("deleteReportDocument").Produces(StatusCodes.Status403Forbidden);
    }

    /// <summary>The user's reports, then those others share with everyone. Blocks are left out: read one report for them.</summary>
    private static async Task<Ok<IReadOnlyList<ReportDocumentSummaryDto>>> List(ClaimsPrincipal p, ReportDocumentService reports, CancellationToken ct)
    {
        string me = PortalUserClaims.Of(p).Id;
        return TypedResults.Ok<IReadOnlyList<ReportDocumentSummaryDto>>([.. (await reports.ListAsync(me, ct)).Select(r => ReportDocumentSummaryDto.Of(r, me))]);
    }

    private static async Task<Results<Ok<ReportDocumentDto>, NotFound>> Get(Guid reportId, ClaimsPrincipal p, ReportDocumentService reports, HttpContext http, CancellationToken ct)
    {
        string me = PortalUserClaims.Of(p).Id;
        if (await reports.GetAsync(reportId, me, ct) is not { } doc) return TypedResults.NotFound();
        http.Response.Headers.ETag = doc.ETag;
        return TypedResults.Ok(ReportDocumentDto.Of(doc, me));
    }

    private static async Task<Results<Created<ReportDocumentDto>, ValidationProblem, Conflict>> Create(
        [FromBody] SaveReportDocumentRequest body, ClaimsPrincipal p, ReportDocumentService reports, HttpContext http, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        ReportContent content = ReportDocumentService.Check(body.ToInput(), errors);
        if (errors.Count > 0) return TypedResults.ValidationProblem(errors);
        PortalUser user = PortalUserClaims.Of(p);
        (SaveOutcome outcome, ReportDocumentModel? doc) = await reports.CreateAsync(user.Id, user.Name, content, ct);
        if (outcome == SaveOutcome.TooMany) return TypedResults.Conflict();
        http.Response.Headers.ETag = doc!.ETag;
        return TypedResults.Created($"/api/v1/report-documents/{doc.Id}", ReportDocumentDto.Of(doc, user.Id));
    }

    /// <summary>Replaces the whole report. Owner only (403 for a report shared with everyone). With If-Match, only when unchanged (else 412).</summary>
    private static async Task<Results<Ok<ReportDocumentDto>, ValidationProblem, NotFound, StatusCodeHttpResult>> Update(
        Guid reportId, [FromBody] SaveReportDocumentRequest body, [FromHeader(Name = "If-Match")] string? ifMatch,
        ClaimsPrincipal p, ReportDocumentService reports, HttpContext http, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        ReportContent content = ReportDocumentService.Check(body.ToInput(), errors);
        if (errors.Count > 0) return TypedResults.ValidationProblem(errors);
        PortalUser user = PortalUserClaims.Of(p);
        (SaveOutcome outcome, ReportDocumentModel? doc) = await reports.UpdateAsync(reportId, user.Id, user.Name, ifMatch, content, ct);
        switch (outcome)
        {
            case SaveOutcome.Saved:
                http.Response.Headers.ETag = doc!.ETag;
                return TypedResults.Ok(ReportDocumentDto.Of(doc, user.Id));
            case SaveOutcome.NotFound:
                return TypedResults.NotFound();
            case SaveOutcome.Forbidden:
                return TypedResults.StatusCode(StatusCodes.Status403Forbidden);
            default:
                return TypedResults.StatusCode(StatusCodes.Status412PreconditionFailed);
        }
    }

    /// <summary>Deletes the user's own report. Operators and admins may also delete an automatic one; it is not made again by itself.</summary>
    private static async Task<Results<NoContent, NotFound, StatusCodeHttpResult>> Delete(
        Guid reportId, ClaimsPrincipal p, ReportDocumentService reports, CancellationToken ct) =>
        await reports.DeleteAsync(reportId, PortalUserClaims.Of(p).Id, p.IsInRole(Fbmcp.Auth.AuthRoles.Operator) || p.IsInRole(Fbmcp.Auth.AuthRoles.Admin), ct) switch
        {
            SaveOutcome.Saved => TypedResults.NoContent(),
            SaveOutcome.Forbidden => TypedResults.StatusCode(StatusCodes.Status403Forbidden),
            _ => TypedResults.NotFound(),
        };
}
