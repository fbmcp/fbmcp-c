// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Fbmcp.Api.Auth;
using Fbmcp.Api.Core.Search;
using Fbmcp.Api.Data;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.Operator;

/// <summary>Runs, filtered rows, similar rows and summaries for the portal (docs/plan.md 6 and 5.9).</summary>
internal static class DataEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        RouteGroupBuilder runs = api.MapGroup("/runs").WithTags("Runs").RequireAuthorization(Policies.Viewer);
        runs.MapGet("", ListRuns).WithName("listRuns");
        runs.MapGet("/{runId}", GetRun).WithName("getRun");
        runs.MapGet("/{runId}/events", RunEvents).WithName("listRunEvents");

        RouteGroupBuilder rows = api.MapGroup("/rows").WithTags("Rows").RequireAuthorization(Policies.Viewer);
        rows.MapGet("", SearchRows).WithName("searchRows");
        rows.MapGet("/histogram", Histogram).WithName("getRowHistogram");
        rows.MapGet("/series", Series).WithName("getRowSeries");
        rows.MapGet("/export", ExportRows).WithName("exportRows").Produces(StatusCodes.Status200OK, contentType: "text/csv");
        rows.MapGet("/{id:long}", GetRow).WithName("getRow");
        rows.MapGet("/{id:long}/same-event", SameEvent).WithName("listSameEventRows");
        rows.MapGet("/{id:long}/similar-text", SimilarText).WithName("listSimilarTextRows");
        rows.MapGet("/{id:long}/similar-meaning", SimilarMeaning).WithName("listSimilarMeaningRows");
        rows.MapPost("/ask", Ask).WithName("askRows");

        RouteGroupBuilder summaries = api.MapGroup("/summaries").WithTags("Summaries").RequireAuthorization(Policies.Viewer);
        summaries.MapGet("", ListSummaries).WithName("listSummaries");
        summaries.MapGet("/totals", Totals).WithName("getSummaryTotals");
    }

    private static async Task<Ok<PageOf<RunDto>>> ListRuns([AsParameters] RunQuery q, FbmcpDbContext db, CancellationToken ct)
    {
        IQueryable<Run> query = db.Runs.AsNoTracking();
        if (q.WorkflowId is not null) query = query.Where(r => r.WorkflowId == q.WorkflowId);
        if (q.AgentId is not null) query = query.Where(r => r.AgentId == q.AgentId);
        if (q.Origin is not null) query = query.Where(r => r.Origin == q.Origin);
        if (q.CycleId is not null) query = query.Where(r => r.CycleId == q.CycleId);
        if (q.WorkId is not null) query = query.Where(r => r.WorkId == q.WorkId);
        int total = await query.CountAsync(ct);
        List<Run> items = await query.OrderByDescending(r => r.CreatedAt).Skip((q.P - 1) * q.Size).Take(q.Size).ToListAsync(ct);
        return TypedResults.Ok(new PageOf<RunDto>(items.Select(RunDto.From).ToList(), q.P, q.Size, total));
    }

    private static async Task<Results<Ok<RunDetailDto>, NotFound>> GetRun(string runId, FbmcpDbContext db, CancellationToken ct) =>
        await db.Runs.AsNoTracking().FirstOrDefaultAsync(r => r.RunId == runId, ct) is { } r
            ? TypedResults.Ok(new RunDetailDto(RunDto.From(r), r.Result is null ? null : JsonNode.Parse(r.Result) as JsonObject))
            : TypedResults.NotFound();

    private static async Task<Ok<IReadOnlyList<RunEventDto>>> RunEvents(
        string runId, long? afterSeq, int? limit, FbmcpDbContext db, CancellationToken ct)
    {
        long after = afterSeq ?? 0;
        List<RunEvent> events = await db.RunEvents.AsNoTracking().Where(e => e.RunId == runId && e.Seq > after)
            .OrderBy(e => e.Seq).Take(Math.Clamp(limit ?? 500, 1, 5000)).ToListAsync(ct);
        return TypedResults.Ok<IReadOnlyList<RunEventDto>>(events.Select(RunEventDto.From).ToList());
    }

    private static async Task<Ok<PageOf<RowDto>>> SearchRows([AsParameters] RowQuery q, RowSearchService search, CancellationToken ct)
    {
        (IReadOnlyList<ReportRow> items, int total) = await search.SearchAsync(q.ToFilter(), q.P, q.Size, ct);
        return TypedResults.Ok(new PageOf<RowDto>(items.Select(r => RowDto.From(r)).ToList(), q.P, q.Size, total));
    }

    private static async Task<Results<Ok<RowHistogramDto>, ValidationProblem>> Histogram(
        [AsParameters] RowHistogramQuery q, RowHistogramService histograms, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        if (q.From is null) errors["from"] = ["required"];
        if (q.To is null) errors["to"] = ["required"];
        if (q.From is not null && q.To is not null && q.To <= q.From) errors["to"] = ["must be after from"];
        if (q.Buckets is < 1 or > RowHistogramService.MaxBuckets) errors["buckets"] = [$"1-{RowHistogramService.MaxBuckets}"];
        if (q.MaxSeries is < 1 or > RowHistogramService.MaxSeries) errors["maxSeries"] = [$"1-{RowHistogramService.MaxSeries}"];
        HistogramSplit? split = q.By switch
        {
            null or "" => HistogramSplit.None,
            "terminal" => HistogramSplit.Terminal,
            "workflow" => HistogramSplit.Workflow,
            "archive" => HistogramSplit.Archive,
            "file" => HistogramSplit.File,
            _ => null,
        };
        if (split is null) errors["by"] = ["terminal, workflow, archive, file or empty"];
        if (errors.Count > 0) return TypedResults.ValidationProblem(errors);

        RowHistogram h = await histograms.CountAsync(q.ToFilter(), q.Buckets ?? 200, split!.Value, q.MaxSeries ?? 8, ct);
        return TypedResults.Ok(new RowHistogramDto(h.Start, h.BucketSeconds, h.Buckets, h.Total,
            h.Series.Select(s => new HistogramSeriesDto(s.Key, s.Total, s.Counts)).ToList()));
    }

    private static async Task<Results<Ok<RowSeriesDto>, ValidationProblem>> Series(
        [AsParameters] RowSeriesQuery q, RowSeriesService series, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        if (q.From is null) errors["from"] = ["required"];
        if (q.To is null) errors["to"] = ["required"];
        if (q.From is not null && q.To is not null && q.To <= q.From) errors["to"] = ["must be after from"];
        if (q.Field is null || !RowSeriesService.FieldName().IsMatch(q.Field)) errors["field"] = ["1-128 letters, digits, '_', '.', '-'"];
        if (q.Buckets is < 1 or > RowSeriesService.MaxBuckets) errors["buckets"] = [$"1-{RowSeriesService.MaxBuckets}"];
        SeriesSource? source = q.Source switch
        {
            null or "" or "fields" => SeriesSource.Fields,
            "attrs" => SeriesSource.Attrs,
            _ => null,
        };
        if (source is null) errors["source"] = ["fields or attrs"];
        if (errors.Count > 0) return TypedResults.ValidationProblem(errors);

        RowSeries s = await series.ReadAsync(q.ToFilter(), q.Field!, source!.Value, q.Buckets ?? 400, ct);
        return TypedResults.Ok(new RowSeriesDto(s.Start, s.BucketSeconds, s.Buckets, s.Total, s.Counts, s.Min, s.Max, s.Avg, s.First, s.Last));
    }

    /// <summary>The rows of a search as CSV: the standard columns, then attrs and fields as JSON.</summary>
    private static async Task ExportRows([AsParameters] RowQuery q, RowSearchService search, HttpContext http, CancellationToken ct)
    {
        http.Response.ContentType = "text/csv; charset=utf-8";
        http.Response.Headers.ContentDisposition = "attachment; filename=rows.csv";
        await using var w = new StreamWriter(http.Response.Body, new UTF8Encoding(false));
        await w.WriteLineAsync("id,received_at,run_id,instance,cycle_id,workflow,workflow_revision,config_hash,terminal,archive,inner_archive,file,line,ts,event_date,event_time,raw,attrs,fields,row_hash,hash_ok");
        await foreach (ReportRow r in search.StreamAsync(q.ToFilter()).WithCancellation(ct))
        {
            string[] cells =
            [
                r.Id.ToString(CultureInfo.InvariantCulture), r.ReceivedAt.ToString("O", CultureInfo.InvariantCulture), r.RunId, r.Instance,
                r.CycleId, r.Workflow, r.WorkflowRevision?.ToString(CultureInfo.InvariantCulture) ?? "", r.ConfigHash, r.Terminal,
                r.Archive, r.InnerArchive, r.File, r.Line.ToString(CultureInfo.InvariantCulture),
                r.Ts?.ToString("O", CultureInfo.InvariantCulture) ?? "", r.EventDate ?? "", r.EventTime ?? "", r.Raw, r.Attrs, r.Fields,
                Convert.ToHexStringLower(r.RowHash), r.HashOk?.ToString(CultureInfo.InvariantCulture) ?? "",
            ];
            await w.WriteLineAsync(string.Join(',', cells.Select(Csv)));
        }
    }

    private static string Csv(string s) =>
        s.AsSpan().IndexOfAny(",\"\r\n") >= 0 ? "\"" + s.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : s;

    private static async Task<Results<Ok<RowDto>, NotFound>> GetRow(long id, RowSearchService search, CancellationToken ct) =>
        await search.GetAsync(id, ct) is { } r ? TypedResults.Ok(RowDto.From(r)) : TypedResults.NotFound();

    private static async Task<Results<Ok<SimilarRowsDto>, NotFound>> SameEvent(long id, [AsParameters] SimilarQuery q, RowSearchService search, CancellationToken ct) =>
        Similar(await search.SameEventAsync(id, q.ToFilter(), q.L, ct));

    private static async Task<Results<Ok<SimilarRowsDto>, NotFound>> SimilarText(long id, [AsParameters] SimilarQuery q, RowSearchService search, CancellationToken ct) =>
        Similar(await search.SimilarTextAsync(id, q.MaxDistance ?? RowSearchService.MaxSimhashDistance, q.ToFilter(), q.L, ct));

    private static async Task<Results<Ok<SimilarRowsDto>, NotFound>> SimilarMeaning(long id, [AsParameters] SimilarQuery q, RowSearchService search, CancellationToken ct) =>
        Similar(await search.SimilarMeaningAsync(id, q.ToFilter(), q.L, ct));

    private static async Task<Results<Ok<SimilarRowsDto>, ValidationProblem>> Ask([FromBody] AskRequest body, RowSearchService search, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(body.Question) || body.Question.Length > 2000)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["question"] = ["1-2000 characters"] });
        }
        var filter = new RowFilter { Workflow = body.Workflow, Terminal = body.Terminal, From = body.From, To = body.To };
        SimilarResult r = await search.AskAsync(body.Question, filter, Math.Clamp(body.Limit ?? 50, 1, 500), ct);
        return TypedResults.Ok(ToDto(r));
    }

    private static Results<Ok<SimilarRowsDto>, NotFound> Similar(SimilarResult r) =>
        r.Outcome == SimilarOutcome.RowNotFound ? TypedResults.NotFound() : TypedResults.Ok(ToDto(r));

    /// <summary>Outcome is "found", "notIndexed" (no vector yet) or "modelUnavailable"; rows are empty unless found.</summary>
    private static SimilarRowsDto ToDto(SimilarResult r) => new(
        JsonNamingPolicyCamel(r.Outcome.ToString()), r.Hits.Select(h => RowDto.From(h.Row, h.Distance)).ToList());

    private static string JsonNamingPolicyCamel(string s) => char.ToLowerInvariant(s[0]) + s[1..];

    private static async Task<Ok<PageOf<SummaryDto>>> ListSummaries([AsParameters] SummaryQuery q, SummaryQueries summaries, CancellationToken ct)
    {
        (IReadOnlyList<RunSummary> items, int total) = await summaries.ListAsync(q.ToFilter(), q.P, q.Size, ct);
        return TypedResults.Ok(new PageOf<SummaryDto>(items.Select(SummaryDto.From).ToList(), q.P, q.Size, total));
    }

    private static async Task<Ok<IReadOnlyList<SummaryTotalDto>>> Totals([AsParameters] SummaryQuery q, SummaryQueries summaries, CancellationToken ct)
    {
        string by = q.By ?? "terminal";
        IReadOnlyList<SummaryTotal> totals = await summaries.TotalsAsync(q.ToFilter(),
            by.Contains("terminal", StringComparison.Ordinal), by.Contains("day", StringComparison.Ordinal), ct);
        return TypedResults.Ok<IReadOnlyList<SummaryTotalDto>>(totals
            .Select(t => new SummaryTotalDto(t.Terminal, t.Day, t.Matched, t.Runs, t.FirstTs, t.LastTs)).ToList());
    }
}
