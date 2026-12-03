// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using Fbmcp.Api.Auth;
using Fbmcp.Api.Core.Search;
using Fbmcp.Api.Data;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.Operator;

/// <summary>Runs, filtered rows and summaries for the portal (docs/features/operator-api.md).</summary>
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
        rows.MapGet("/attrs", Attrs).WithName("getRowAttrs");
        rows.MapGet("/{id:long}", GetRow).WithName("getRow");

        RouteGroupBuilder summaries = api.MapGroup("/summaries").WithTags("Summaries").RequireAuthorization(Policies.Viewer);
        summaries.MapGet("", ListSummaries).WithName("listSummaries");
        summaries.MapGet("/totals", Totals).WithName("getSummaryTotals");

        RouteGroupBuilder categories = api.MapGroup("/categories").WithTags("Categories").RequireAuthorization(Policies.Viewer);
        categories.MapGet("", Categories).WithName("listCategoryTotals");
        categories.MapGet("/totals", CategoryTotals).WithName("getCategoryTotals");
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

    private static async Task<Results<Ok<RowHistogramDto>, ValidationProblem, StatusCodeHttpResult>> Histogram(
        [AsParameters] RowHistogramQuery q, RowHistogramService histograms, ChartCache cache, HttpContext http, CancellationToken ct)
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

        string etag = cache.ETag(http.Request);
        if (ChartCache.NotModified(http, etag)) return TypedResults.StatusCode(StatusCodes.Status304NotModified);
        return TypedResults.Ok(await cache.GetAsync(etag, async () =>
        {
            RowHistogram h = await histograms.CountAsync(q.ToFilter(), q.Buckets ?? 200, split!.Value, q.MaxSeries ?? 8, ct);
            return new RowHistogramDto(h.Start, h.BucketSeconds, h.Buckets, h.Total,
                h.Series.Select(s => new HistogramSeriesDto(s.Key, s.Total, s.Counts)).ToList());
        }));
    }

    private static async Task<Results<Ok<RowSeriesDto>, ValidationProblem, StatusCodeHttpResult>> Series(
        [AsParameters] RowSeriesQuery q, RowSeriesService series, ChartCache cache, HttpContext http, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        if (q.From is null) errors["from"] = ["required"];
        if (q.To is null) errors["to"] = ["required"];
        if (q.From is not null && q.To is not null && q.To <= q.From) errors["to"] = ["must be after from"];
        if (q.Attr is null || !RowSeriesService.AttrName().IsMatch(q.Attr)) errors["attr"] = ["1-128 letters, digits, '_', '.', '-'"];
        if (q.Buckets is < 1 or > RowSeriesService.MaxBuckets) errors["buckets"] = [$"1-{RowSeriesService.MaxBuckets}"];
        if (errors.Count > 0) return TypedResults.ValidationProblem(errors);

        string etag = cache.ETag(http.Request);
        if (ChartCache.NotModified(http, etag)) return TypedResults.StatusCode(StatusCodes.Status304NotModified);
        return TypedResults.Ok(await cache.GetAsync(etag, async () =>
        {
            RowSeries s = await series.ReadAsync(q.ToFilter(), q.Attr!, q.Buckets ?? 400, ct);
            return new RowSeriesDto(s.Start, s.BucketSeconds, s.Buckets, s.Total, s.Counts, s.Min, s.Max, s.Avg, s.First, s.Last);
        }));
    }

    private static async Task<Results<Ok<IReadOnlyList<RowAttrDto>>, ValidationProblem, StatusCodeHttpResult>> Attrs(
        [AsParameters] RowAttrsQuery q, RowAttrsService attrs, ChartCache cache, HttpContext http, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        if (q.From is null) errors["from"] = ["required"];
        if (q.To is null) errors["to"] = ["required"];
        if (q.From is not null && q.To is not null && q.To <= q.From) errors["to"] = ["must be after from"];
        if (errors.Count > 0) return TypedResults.ValidationProblem(errors);

        string etag = cache.ETag(http.Request);
        if (ChartCache.NotModified(http, etag)) return TypedResults.StatusCode(StatusCodes.Status304NotModified);
        return TypedResults.Ok(await cache.GetAsync(etag, async () =>
        {
            IReadOnlyList<RowAttr> found = await attrs.ListAsync(q.ToFilter(), ct);
            return (IReadOnlyList<RowAttrDto>)[.. found.Select(a => new RowAttrDto(a.Attr, a.Count, a.Min, a.Max))];
        }));
    }

    private static async Task<Results<Ok<RowDto>, NotFound>> GetRow(long id, RowSearchService search, CancellationToken ct) =>
        await search.GetAsync(id, ct) is { } r ? TypedResults.Ok(RowDto.From(r)) : TypedResults.NotFound();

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

    /// <summary>The top category values of a range, most matches first (the ranking panel).</summary>
    private static async Task<Results<Ok<IReadOnlyList<CategoryTotalDto>>, ValidationProblem>> Categories(
        [AsParameters] CategoryQuery q, CategoryQueries categories, CancellationToken ct)
    {
        if (q.Max is < 1 or > CategoryQueries.MaxTop)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["max"] = [$"1-{CategoryQueries.MaxTop}"] });
        }
        IReadOnlyList<CategoryTotal> totals = await categories.TopAsync(q.ToFilter(), q.Max ?? 20, ct);
        return TypedResults.Ok<IReadOnlyList<CategoryTotalDto>>(totals
            .Select(t => new CategoryTotalDto(t.Name, t.Value, t.Matched, t.Runs, t.FirstTs, t.LastTs)).ToList());
    }

    /// <summary>Matches per category value per day (or per value), the top series and one "other".</summary>
    private static async Task<Results<Ok<IReadOnlyList<CategorySeriesDto>>, ValidationProblem>> CategoryTotals(
        [AsParameters] CategoryQuery q, CategoryQueries categories, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        if (q.MaxSeries is < 1 or > CategoryQueries.MaxSeries)
        {
            errors["maxSeries"] = [$"1-{CategoryQueries.MaxSeries}"];
        }
        if (q.By is not null && q.By != "" && q.By != "day")
        {
            errors["by"] = ["day or empty"];
        }
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }
        IReadOnlyList<CategorySeries> totals = await categories.TotalsAsync(q.ToFilter(), q.By == "day", q.MaxSeries ?? 8, ct);
        return TypedResults.Ok<IReadOnlyList<CategorySeriesDto>>(totals
            .Select(t => new CategorySeriesDto(t.Day, t.Name, t.Value, t.Matched, t.Runs)).ToList());
    }
}
