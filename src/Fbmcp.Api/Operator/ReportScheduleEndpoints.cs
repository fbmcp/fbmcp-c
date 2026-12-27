// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using System.Text.Json.Nodes;
using Fbmcp.Api.Auth;
using Fbmcp.Api.Core.AutoReports;
using Fbmcp.Api.Core.Portal;
using Fbmcp.Api.Core.ReportDocuments;
using Fbmcp.Api.Core;
using Fbmcp.Api.Hosting;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Fbmcp.Api.Operator;

/// <summary>
/// The schedules of the automatic reports (docs/features/automatic-reports.md): read by all, changed by operators and
/// admins. The reports themselves are report documents.
/// </summary>
internal static class ReportScheduleEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        RouteGroupBuilder g = api.MapGroup("/report-schedules").WithTags("Report schedules");
        g.MapGet("", List).WithName("listReportSchedules").RequireAuthorization(Policies.Viewer);
        g.MapPut("", Save).WithName("storeReportSchedule").RequireAuthorization(Policies.Operator);
        g.MapPost("/produce", Produce).WithName("produceReport").RequireAuthorization(Policies.Operator);
    }

    private static async Task<Ok<IReadOnlyList<ReportScheduleDto>>> List(
        ClaimsPrincipal p, IOptions<AccessOptions> access, AutoReportService reports, CancellationToken ct)
    {
        IEnumerable<ReportScheduleDto> schedules = (await reports.SchedulesAsync(ct)).Select(ReportScheduleDto.Of);
        if (access.Value.HidesStaff(p)) schedules = schedules.Select(s => s with { UpdatedBy = "" });
        return TypedResults.Ok<IReadOnlyList<ReportScheduleDto>>([.. schedules]);
    }

    private static async Task<Results<Ok<ReportScheduleDto>, ValidationProblem, NotFound>> Save(
        [FromBody] SaveReportScheduleRequest body, ClaimsPrincipal p, AutoReportService reports, PortalActionLog log, CancellationToken ct)
    {
        if (Check(body.Preset, body.Workspace, body.Cadence) is { } errors) return TypedResults.ValidationProblem(errors);
        PortalUser user = PortalUserClaims.Of(p);
        if (await reports.SaveScheduleAsync(body.Preset!, body.Workspace!, body.Cadence!, body.Enabled, body.UseAi, user.Name, ct) is not { } saved)
        {
            return TypedResults.NotFound();
        }
        await log.RecordAsync(user, "report-schedule.stored", "report-schedule", $"{body.Preset}/{body.Cadence}",
            new JsonObject { ["workspace"] = body.Workspace, ["enabled"] = body.Enabled, ["useAi"] = body.UseAi }, ct);
        return TypedResults.Ok(ReportScheduleDto.Of(saved));
    }

    /// <summary>Makes a report now, in place of the one made before for the same days. Its AI summary follows shortly after.</summary>
    private static async Task<Results<Ok<ReportDocumentDto>, ValidationProblem, NotFound, ProblemHttpResult>> Produce(
        [FromBody] ProduceReportRequest body, ClaimsPrincipal p, AutoReportService reports, AutoReportRunner runner, PortalActionLog log, CancellationToken ct)
    {
        if (Check(body.Preset, body.Workspace, body.Cadence) is { } errors) return TypedResults.ValidationProblem(errors);
        (ProduceOutcome outcome, ReportDocumentModel? doc) = await reports.ProduceAsync(body.Preset!, body.Workspace!, body.Cadence!, body.Day, ct);
        switch (outcome)
        {
            case ProduceOutcome.Made:
                PortalUser user = PortalUserClaims.Of(p);
                await log.RecordAsync(user, "report.produced", "report-document", doc!.Id.ToString(), new JsonObject { ["title"] = doc.Title }, ct);
                runner.Wake();
                return TypedResults.Ok(ReportDocumentDto.Of(doc, user.Id));
            case ProduceOutcome.UnknownWorkspace:
                return TypedResults.NotFound();
            case ProduceOutcome.NotOver:
                return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["day"] = ["the period is not over yet"] });
            case ProduceOutcome.NoData:
                return TypedResults.Problem("There is no data in this period.", statusCode: StatusCodes.Status409Conflict);
            default:
                return TypedResults.Problem("The report is being made already. Try again in a moment.", statusCode: StatusCodes.Status409Conflict);
        }
    }

    private static Dictionary<string, string[]>? Check(string? preset, string? workspace, string? cadence)
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(preset)) errors["preset"] = ["required"];
        if (string.IsNullOrWhiteSpace(workspace)) errors["workspace"] = ["required"];
        if (!Cadences.IsKnown(cadence)) errors["cadence"] = [$"one of {string.Join(", ", Cadences.All)}"];
        return errors.Count == 0 ? null : errors;
    }
}
