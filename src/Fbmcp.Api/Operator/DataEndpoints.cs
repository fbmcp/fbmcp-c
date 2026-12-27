// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using Fbmcp.Api.Auth;
using Fbmcp.Api.Core;
using Fbmcp.Auth;
using Fbmcp.Api.Core.Configs;
using Fbmcp.Api.Core.Measures;
using Fbmcp.Api.Core.Reports;
using Fbmcp.Api.Core.Rules;
using Fbmcp.Api.Core.Search;
using Fbmcp.Api.Core.Settings;
using Fbmcp.Api.Data;
using Fbmcp.Api.Hosting;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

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

        api.MapGet("/overview", GetOverview).WithTags("Overview").WithName("getOverview").RequireAuthorization(Policies.Viewer);
        api.MapGet("/reports", GetReport).WithTags("Reports").WithName("getReport").RequireAuthorization(Policies.Viewer);
        api.MapPost("/query", RunAnalyticalQuery).WithTags("Query").WithName("queryAnalytics").RequireAuthorization(Policies.Viewer);

        RouteGroupBuilder summaries = api.MapGroup("/summaries").WithTags("Summaries").RequireAuthorization(Policies.Viewer);
        summaries.MapGet("", ListSummaries).WithName("listSummaries");
        summaries.MapGet("/totals", Totals).WithName("getSummaryTotals");

        RouteGroupBuilder categories = api.MapGroup("/categories").WithTags("Categories").RequireAuthorization(Policies.Viewer);
        categories.MapGet("", Categories).WithName("listCategoryTotals");
        categories.MapGet("/totals", CategoryTotals).WithName("getCategoryTotals");

        RouteGroupBuilder measures = api.MapGroup("/measures").WithTags("Measures").RequireAuthorization(Policies.Viewer);
        measures.MapGet("", Measures).WithName("listMeasureTotals");
        measures.MapGet("/distribution", MeasureDistribution).WithName("getMeasureDistribution");
        measures.MapGet("/changes", MeasureChangesOf).WithName("listMeasureChanges");
        measures.MapGet("/asof", MeasuresAsOf).WithName("listMeasuresAsOf");
        measures.MapPost("/join", JoinMeasures).WithName("joinMeasures");

        RouteGroupBuilder rules = api.MapGroup("/rules").WithTags("Rules").RequireAuthorization(Policies.Viewer);
        rules.MapGet("", ListRules).WithName("listRules");
        rules.MapGet("/totals", RuleTotals).WithName("getRuleTotals");
        rules.MapGet("/histogram", RuleHistogram).WithName("getRuleHistogram");
        rules.MapGet("/durations", RuleDurations).WithName("getRuleDurations");
        rules.MapGet("/results", RuleResultsOf).WithName("getRuleResults");
        rules.MapPost("/preview", PreviewRule).WithName("previewRule").RequireAuthorization(Policies.Operator);
    }

    /// <summary>All workflows' Overview numbers in one answer; <c>at</c> (default now) is the end of the last 24 hours; <c>workflow</c> limits it to one.</summary>
    private static async Task<Ok<OverviewDto>> GetOverview(DateTimeOffset? at, string? workflow, OverviewQueries overview, TimeProvider time, CancellationToken ct)
    {
        Overview o = await overview.LoadAsync(at ?? time.GetUtcNow(), workflow, ct);
        return TypedResults.Ok(new OverviewDto(o.At, o.BaselineDays, [.. o.Workflows.Select(OverviewWorkflowDto.From)]));
    }

    /// <summary>
    /// A top-down report of whole UTC days (docs/features/reports.md): summary, periods, the worst period, issues,
    /// worst and best terminals, and chart data with what stands out. Reads only pre-counted tables.
    /// </summary>
    private static async Task<Results<Ok<Report>, ValidationProblem>> GetReport(
        [AsParameters] ReportQuery q, ReportService reports, FbmcpDbContext db, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        string[] ids = [.. (q.Workflow ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.Ordinal)];
        if (ids.Length is 0 or > ReportMath.MaxWorkflows)
        {
            errors["workflow"] = [$"1-{ReportMath.MaxWorkflows} workflow ids, comma-separated"];
        }
        else
        {
            List<string> known = await db.Workflows.AsNoTracking().Where(w => ids.Contains(w.Id)).Select(w => w.Id).ToListAsync(ct);
            string[] unknown = [.. ids.Except(known, StringComparer.Ordinal)];
            if (unknown.Length > 0) errors["workflow"] = [$"unknown workflow: {string.Join(", ", unknown)}"];
        }
        if (q.From is null || q.To is null) errors["from"] = ["from and to are required (yyyy-MM-dd, both included)"];
        else if (q.From > q.To) errors["from"] = ["from must not be after to"];
        else if (ReportMath.Days(q.From.Value, q.To.Value) > ReportMath.MaxDays) errors["to"] = [$"at most {ReportMath.MaxDays} days"];
        if ((q.CompareFrom is null) != (q.CompareTo is null)) errors["compareFrom"] = ["give both compareFrom and compareTo, or neither"];
        else if (q.CompareFrom > q.CompareTo) errors["compareFrom"] = ["compareFrom must not be after compareTo"];
        else if (q.CompareFrom is { } cf && q.CompareTo is { } ctd && ReportMath.Days(cf, ctd) > ReportMath.MaxDays) errors["compareTo"] = [$"at most {ReportMath.MaxDays} days"];
        ReportGranularity? granularity = q.Granularity switch
        {
            null or "" or "auto" => null,
            "day" => ReportGranularity.Day,
            "week" => ReportGranularity.Week,
            "month" => ReportGranularity.Month,
            _ => (ReportGranularity)(-1),
        };
        if (granularity == (ReportGranularity)(-1)) errors["granularity"] = ["auto, day, week or month"];
        if (q.Top is < 1 or > ReportMath.MaxTop) errors["top"] = [$"1-{ReportMath.MaxTop}"];
        if (errors.Count > 0) return TypedResults.ValidationProblem(errors);

        DateOnly from = q.From!.Value, to = q.To!.Value;
        int days = ReportMath.Days(from, to);
        // By default the comparison range is the same number of days right before the range.
        DateOnly compareTo = q.CompareTo ?? from.AddDays(-1), compareFrom = q.CompareFrom ?? from.AddDays(-days);
        var request = new ReportRequest(ids, from, to, compareFrom, compareTo, granularity ?? ReportMath.Auto(days), q.Top ?? 10);
        return TypedResults.Ok(await reports.BuildAsync(request, ct));
    }

    private static async Task<Ok<PageOf<RunDto>>> ListRuns(
        [AsParameters] RunQuery q, FbmcpDbContext db, TimeProvider time, DetectionSettingsService settings, CancellationToken ct)
    {
        IQueryable<Run> query = db.Runs.AsNoTracking();
        if (q.WorkflowId is not null) query = query.Where(r => r.WorkflowId == q.WorkflowId);
        if (q.AgentId is not null) query = query.Where(r => r.AgentId == q.AgentId);
        if (q.Origin is not null) query = query.Where(r => r.Origin == q.Origin);
        if (q.CycleId is not null) query = query.Where(r => r.CycleId == q.CycleId);
        if (q.WorkId is not null) query = query.Where(r => r.WorkId == q.WorkId);
        if (q.Active == true)
        {
            // An unfinished run that sent nothing for the configured silence is not going on: its agent stopped.
            var silence = TimeSpan.FromMinutes((await settings.EffectiveAsync(ct))[DetectionSettingsService.RunSilenceMinutes]);
            DateTimeOffset since = time.GetUtcNow() - silence;
            query = query.Where(r => r.FinishedAt == null && (r.LastEventAt ?? r.CreatedAt) > since);
        }
        int total = await query.CountAsync(ct);
        List<Run> items = await query.OrderByDescending(r => r.CreatedAt).Skip((q.P - 1) * q.Size).Take(q.Size).ToListAsync(ct);
        return TypedResults.Ok(new PageOf<RunDto>(items.Select(RunDto.From).ToList(), q.P, q.Size, total));
    }

    private static async Task<Results<Ok<RunDetailDto>, NotFound>> GetRun(
        string runId, FbmcpDbContext db, IOptions<AccessOptions> access, HttpContext http, CancellationToken ct) =>
        await db.Runs.AsNoTracking().FirstOrDefaultAsync(r => r.RunId == runId, ct) is { } r
            // The result names the files that were read and the agent's errors.
            ? TypedResults.Ok(new RunDetailDto(RunDto.From(r), r.Result is null || RouteAudiences.HidesStaff(access.Value, http.User) ? null : JsonNode.Parse(r.Result) as JsonObject))
            : TypedResults.NotFound();

    private static async Task<Ok<IReadOnlyList<RunEventDto>>> RunEvents(
        string runId, long? afterSeq, int? limit, FbmcpDbContext db, CancellationToken ct)
    {
        long after = afterSeq ?? 0;
        List<RunEvent> events = await db.RunEvents.AsNoTracking().Where(e => e.RunId == runId && e.Seq > after)
            .OrderBy(e => e.Seq).Take(Math.Clamp(limit ?? 500, 1, 5000)).ToListAsync(ct);
        return TypedResults.Ok<IReadOnlyList<RunEventDto>>(events.Select(RunEventDto.From).ToList());
    }

    private static async Task<Results<Ok<PageOf<RowDto>>, ValidationProblem>> SearchRows(
        [AsParameters] RowQuery q, RowSearchService search, Datasets datasets, HttpContext http, CancellationToken ct)
    {
        RowFilter f = q.ToFilter();
        Dictionary<string, HashSet<string>> personal = await PersonalFor(f, datasets, http, ct);
        if (RowFilters.Errors(q.Filters) is { } bad) return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["filters"] = bad });
        if (PersonalProbe(f, null, personal) is { } errors) return TypedResults.ValidationProblem(errors);
        (IReadOnlyList<ReportRow> items, int total) = await search.SearchAsync(f, q.P, q.Size, ct);
        return TypedResults.Ok(new PageOf<RowDto>([.. items.Select(r => RowDto.From(r, personal.GetValueOrDefault(r.Workflow)))], q.P, q.Size, total));
    }

    /// <summary>
    /// The personal fields of the workflows a filter reads (docs/features/datasets.md). Empty for admins: they see
    /// personal data; everyone else gets it masked, the AI tools included (they call with the user's own token).
    /// </summary>
    private static async Task<Dictionary<string, HashSet<string>>> PersonalFor(RowFilter f, Datasets datasets, HttpContext http, CancellationToken ct) =>
        http.User.IsInRole(AuthRoles.Admin) ? [] : await datasets.PersonalAsync(f.WorkflowIds, ct);

    /// <summary>
    /// Refuses a filter that would tell a personal value without showing it: an attribute filter on a personal
    /// field, or a value series of one. A text search over the raw line can still find a value; that is a known limit.
    /// </summary>
    private static Dictionary<string, string[]>? PersonalProbe(RowFilter f, string? attr, Dictionary<string, HashSet<string>> personal)
    {
        if (personal.Count == 0) return null;
        var all = new HashSet<string>(personal.Values.SelectMany(p => p), StringComparer.Ordinal);
        var errors = new Dictionary<string, string[]>();
        if (f.Attrs is { Length: > 0 } json)
        {
            try
            {
                if (JsonNode.Parse(json) is JsonObject o && o.Select(p => p.Key).FirstOrDefault(all.Contains) is { } key)
                    errors["attrs"] = [$"'{key}' is personal data; only admins may filter by it"];
            }
            catch (System.Text.Json.JsonException)
            {
                // The search reports a bad filter itself.
            }
        }
        if (f.Filters.FirstOrDefault(x => all.Contains(x.Field)) is { } hidden)
            errors["filters"] = [$"'{hidden.Field}' is personal data; only admins may filter by it"];
        if (attr is not null && all.Contains(attr)) errors["attr"] = [$"'{attr}' is personal data; only admins may chart it"];
        return errors.Count > 0 ? errors : null;
    }

    private static async Task<Results<Ok<RowHistogramDto>, ValidationProblem, StatusCodeHttpResult>> Histogram(
        [AsParameters] RowHistogramQuery q, RowHistogramService histograms, ChartCache cache, Datasets datasets, HttpContext http,
        CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        if (q.From is null) errors["from"] = ["required"];
        if (q.To is null) errors["to"] = ["required"];
        if (q.From is not null && q.To is not null && q.To <= q.From) errors["to"] = ["must be after from"];
        if (q.Buckets is < 1 or > RowHistogramService.MaxBuckets) errors["buckets"] = [$"1-{RowHistogramService.MaxBuckets}"];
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
        if (RowFilters.Errors(q.Filters) is { } bad) errors["filters"] = bad;
        if (PersonalProbe(q.ToFilter(), null, await PersonalFor(q.ToFilter(), datasets, http, ct)) is { } personalErrors)
            foreach ((string k, string[] v) in personalErrors) errors[k] = v;
        int maxSeries = split == HistogramSplit.Workflow ? RowHistogramService.MaxWorkflowSeries : RowHistogramService.MaxSeries;
        if (q.MaxSeries is < 1 || q.MaxSeries > maxSeries) errors["maxSeries"] = [$"1-{maxSeries}"];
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
        [AsParameters] RowSeriesQuery q, RowSeriesService series, ChartCache cache, Datasets datasets, HttpContext http, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        if (q.From is null) errors["from"] = ["required"];
        if (q.To is null) errors["to"] = ["required"];
        if (q.From is not null && q.To is not null && q.To <= q.From) errors["to"] = ["must be after from"];
        if (q.Attr is null || !RowSeriesService.AttrName().IsMatch(q.Attr)) errors["attr"] = ["1-128 letters, digits, '_', '.', '-'"];
        if (RowFilters.Errors(q.Filters) is { } bad) errors["filters"] = bad;
        if (q.Buckets is < 1 or > RowSeriesService.MaxBuckets) errors["buckets"] = [$"1-{RowSeriesService.MaxBuckets}"];
        if (!string.IsNullOrEmpty(q.By) && !RowSeriesService.ByName().IsMatch(q.By)) errors["by"] = ["@source or 1-128 letters, digits, '_', '.', '-'"];
        if (PersonalProbe(q.ToFilter(), q.Attr, await PersonalFor(q.ToFilter(), datasets, http, ct)) is { } personalErrors)
            foreach ((string k, string[] v) in personalErrors) errors[k] = v;
        if (!string.IsNullOrEmpty(q.By) && q.By != "@source")
        {
            Dictionary<string, HashSet<string>> allPersonal = await datasets.PersonalAsync(q.ToFilter().WorkflowIds, ct);
            if (allPersonal.Values.Any(p => p.Contains(q.By)))
            {
                errors["by"] = [$"'{q.By}' is personal data; it cannot be used to split series"];
            }
        }
        if (errors.Count > 0) return TypedResults.ValidationProblem(errors);

        string etag = cache.ETag(http.Request);
        if (ChartCache.NotModified(http, etag)) return TypedResults.StatusCode(StatusCodes.Status304NotModified);
        return TypedResults.Ok(await cache.GetAsync(etag, async () =>
        {
            RowSeries s = await series.ReadAsync(q.ToFilter(), q.Attr!, q.Buckets ?? 400, q.By, ct);
            IReadOnlyList<NamedRowSeriesDto>? split = s.Series?
                .Select(ns => new NamedRowSeriesDto(ns.Key, ns.Total, ns.Counts, ns.Min, ns.Max, ns.Avg, ns.Sum, ns.First, ns.Last))
                .ToList();
            return new RowSeriesDto(s.Start, s.BucketSeconds, s.Buckets, s.Total, s.Counts, s.Min, s.Max, s.Avg, s.Sum, s.First, s.Last, split);
        }));
    }

    private static async Task<Results<Ok<IReadOnlyList<RowAttrDto>>, ValidationProblem, StatusCodeHttpResult>> Attrs(
        [AsParameters] RowAttrsQuery q, RowAttrsService attrs, ChartCache cache, Datasets datasets, HttpContext http, CancellationToken ct)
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
            // Personal fields cannot be charted, so they are left out. The answer is cached per request, not per
            // user, so they are left out for admins too.
            var personal = new HashSet<string>((await datasets.PersonalAsync(q.ToFilter().WorkflowIds, ct)).Values.SelectMany(p => p), StringComparer.Ordinal);
            return (IReadOnlyList<RowAttrDto>)[.. found.Where(a => !personal.Contains(a.Attr)).Select(a => new RowAttrDto(a.Attr, a.Count, a.Min, a.Max))];
        }));
    }

    private static async Task<Results<Ok<RowDto>, NotFound>> GetRow(long id, RowSearchService search, Datasets datasets, HttpContext http, CancellationToken ct)
    {
        if (await search.GetAsync(id, ct) is not { } r) return TypedResults.NotFound();
        Dictionary<string, HashSet<string>> personal = http.User.IsInRole(AuthRoles.Admin) ? [] : await datasets.PersonalAsync([r.Workflow], ct);
        return TypedResults.Ok(RowDto.From(r, personal.GetValueOrDefault(r.Workflow)));
    }

    private static async Task<Ok<PageOf<SummaryDto>>> ListSummaries([AsParameters] SummaryQuery q, SummaryQueries summaries, CancellationToken ct)
    {
        (IReadOnlyList<RunSummary> items, int total) = await summaries.ListAsync(q.ToFilter(), q.P, q.Size, ct);
        return TypedResults.Ok(new PageOf<SummaryDto>(items.Select(SummaryDto.From).ToList(), q.P, q.Size, total));
    }

    private static async Task<Ok<IReadOnlyList<SummaryTotalDto>>> Totals([AsParameters] SummaryQuery q, SummaryQueries summaries, CancellationToken ct)
    {
        string by = q.By ?? "terminal";
        IReadOnlyList<SummaryTotal> totals = await summaries.TotalsAsync(q.ToFilter(),
            by.Contains("terminal", StringComparison.Ordinal), by.Contains("day", StringComparison.Ordinal), ct,
            by.Contains("workflow", StringComparison.Ordinal));
        return TypedResults.Ok<IReadOnlyList<SummaryTotalDto>>(totals
            .Select(t => new SummaryTotalDto(t.Workflow, t.Terminal, t.Day, t.Matched, t.Runs, t.FirstTs, t.LastTs)).ToList());
    }

    /// <summary>Every category value of a range, most matches first, one page at a time (the ranking panel).</summary>
    private static async Task<Ok<PageOf<CategoryTotalDto>>> Categories(
        [AsParameters] CategoryQuery q, CategoryQueries categories, CancellationToken ct)
    {
        CategoryPage page = await categories.TopAsync(q.ToFilter(), q.P, q.Size, ct);
        return TypedResults.Ok(new PageOf<CategoryTotalDto>(
            [.. page.Items.Select(t => new CategoryTotalDto(t.Name, t.Value, t.Matched, t.Runs, t.FirstTs, t.LastTs))], q.P, q.Size, page.Total));
    }

    /// <summary>Matches per category value per day (or per value): the chosen values, or the top ones. Nothing is folded into "other".</summary>
    private static async Task<Results<Ok<IReadOnlyList<CategorySeriesDto>>, ValidationProblem>> CategoryTotals(
        [AsParameters] CategoryQuery q, CategoryQueries categories, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        if (q.MaxSeries is < 1 or > CategoryQueries.MaxSeries)
        {
            errors["maxSeries"] = [$"1-{CategoryQueries.MaxSeries}"];
        }
        if (q.Value is { Length: > CategoryQueries.MaxSeries })
        {
            errors["value"] = [$"at most {CategoryQueries.MaxSeries} values"];
        }
        if (q.By is not null && q.By != "" && q.By != "day")
        {
            errors["by"] = ["day or empty"];
        }
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }
        IReadOnlyList<CategorySeries> totals = await categories.TotalsAsync(q.ToFilter(), q.By == "day",
            q.Value is { Length: > 0 } chosen ? chosen.Length : q.MaxSeries ?? 8, ct);
        return TypedResults.Ok<IReadOnlyList<CategorySeriesDto>>(totals
            .Select(t => new CategorySeriesDto(t.Day, t.Name, t.Value, t.Matched, t.Runs)).ToList());
    }

    /// <summary>
    /// A measure per value of one dimension, one page at a time (docs/features/measures.md). Every value is listed;
    /// a personal field is refused.
    /// </summary>
    private static async Task<Results<Ok<PageOf<MeasureTotalDto>>, ValidationProblem>> Measures(
        [AsParameters] MeasureQuery q, MeasureQueries measures, CancellationToken ct)
    {
        if (await CheckMeasureAsync(q, measures, ct) is { } problem) return problem;
        string sort = q.Sort is { Length: > 0 } s ? s : "n";
        MeasurePage page = await measures.TopAsync(ToFilter(q), sort, q.Desc ?? sort != "value", q.P, q.Size, ct);
        return TypedResults.Ok(new PageOf<MeasureTotalDto>([.. page.Items.Select(t =>
            new MeasureTotalDto(t.Value, t.N, t.Invalid, t.Sum, t.Mean, t.Min, t.Max, t.P10, t.P50, t.P90, t.Runs))], q.P, q.Size, page.Total));
    }

    /// <summary>The spread of a measure over the rows of one dimension value; 404 when it has none.</summary>
    private static async Task<Results<Ok<MeasureDistributionDto>, NotFound, ValidationProblem>> MeasureDistribution(
        [AsParameters] MeasureQuery q, MeasureQueries measures, CancellationToken ct)
    {
        if (await CheckMeasureAsync(q, measures, ct) is { } problem) return problem;
        if (string.IsNullOrEmpty(q.Measure))
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["measure"] = ["a measure field; the row count has no spread"] });
        }
        if (await measures.DistributionAsync(ToFilter(q), q.Value ?? "", ct) is not { } d) return TypedResults.NotFound();
        return TypedResults.Ok(new MeasureDistributionDto(d.N, d.Invalid, d.Sum, d.Mean, d.Min, d.Max, d.Exact,
            d.Quantiles["p10"], d.Quantiles["p25"], d.Quantiles["p50"], d.Quantiles["p75"], d.Quantiles["p90"],
            [.. d.Points.Select(p => new MeasurePointDto(p.Value, p.Count))]));
    }

    /// <summary>
    /// What the last read of a dedupe workflow changed, the largest relative changes first (docs/features/measures.md).
    /// Empty items before a second read.
    /// </summary>
    private static async Task<Results<Ok<MeasureChangesDto>, ValidationProblem>> MeasureChangesOf(
        string? workflow, long? minRows, int? limit, MeasureChanges changes, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrEmpty(workflow) || workflow.Contains(',')) errors["workflow"] = ["one workflow id"];
        if (minRows is < 1) errors["minRows"] = ["1 or more"];
        if (limit is < 1 or > 100) errors["limit"] = ["1-100"];
        if (errors.Count > 0) return TypedResults.ValidationProblem(errors);
        MeasureChangeList list = await changes.ListAsync(workflow!, minRows ?? 10, limit ?? 20, ct);
        static ExportSideDto? Side(ExportSide? s) => s is null ? null : new ExportSideDto(s.RunId, s.At, s.Rows);
        return TypedResults.Ok(new MeasureChangesDto(Side(list.Previous), Side(list.Current), [.. list.Items.Select(i =>
            new MeasureChangeDto(i.Dimension, i.Value, i.Measure, i.BeforeN, i.BeforeMean, i.AfterN, i.AfterMean, i.Score))]));
    }

    /// <summary>
    /// A dedupe workflow's measure per UTC day and dimension value as it stood at <c>asOf</c> (docs/features/measures.md):
    /// pace, for example the bookings held for each stay day as of an earlier day. Dimension and measure "" give the row
    /// count of all rows. At most 400 days from..to.
    /// </summary>
    private static async Task<Results<Ok<MeasuresAsOfDto>, ValidationProblem>> MeasuresAsOf(
        string? workflow, DateTimeOffset? asOf, string? dimension, string? measure, DateOnly? from, DateOnly? to,
        Fbmcp.Api.Core.Dedupe.AsOfTotals asOfTotals, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrEmpty(workflow) || workflow.Contains(',')) errors["workflow"] = ["one workflow id"];
        if (asOf is null) errors["asOf"] = ["a time"];
        if (from is null || to is null) errors["from"] = ["from and to: UTC days"];
        else if (to < from || to.Value.DayNumber - from.Value.DayNumber >= Fbmcp.Api.Core.Dedupe.AsOfTotals.MaxDays)
            errors["to"] = [$"from to to: 1-{Fbmcp.Api.Core.Dedupe.AsOfTotals.MaxDays} days"];
        if (errors.Count > 0) return TypedResults.ValidationProblem(errors);
        (Fbmcp.Api.Core.Dedupe.AsOfOutcome outcome, IReadOnlyList<Fbmcp.Api.Core.Dedupe.AsOfTotal> items) =
            await asOfTotals.ListAsync(workflow!, asOf!.Value, dimension ?? "", measure ?? "", from!.Value, to!.Value, ct);
        return outcome switch
        {
            Fbmcp.Api.Core.Dedupe.AsOfOutcome.NotDedupe => TypedResults.ValidationProblem(new Dictionary<string, string[]>
                { ["workflow"] = ["not a dedupe workflow (dataset.dedupe): its rows are never replaced"] }),
            Fbmcp.Api.Core.Dedupe.AsOfOutcome.Personal => TypedResults.ValidationProblem(new Dictionary<string, string[]>
                { ["dimension"] = ["personal data is never added up"] }),
            _ => TypedResults.Ok(new MeasuresAsOfDto(asOf.Value, [.. items.Select(i => new MeasureAsOfDto(i.Day, i.Value, i.N, i.Sum, i.Mean))])),
        };
    }

    /// <summary>
    /// Workflows side by side by their dataset subject (docs/features/measures.md): one row per subject, one value per
    /// column, null where the subject has no rows. Read-only; a POST because the columns are a list.
    /// </summary>
    private static async Task<Results<Ok<JoinDto>, ValidationProblem>> JoinMeasures(JoinRequest q, SubjectJoin join, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        var columns = new List<JoinColumn>();
        if (q.Columns is not { Count: > 0 } || q.Columns.Count > SubjectJoin.MaxColumns) errors["columns"] = [$"1-{SubjectJoin.MaxColumns} columns"];
        foreach (JoinColumnRequest c in q.Columns ?? [])
        {
            JoinKind? kind = SubjectJoin.KindOf(c.Kind);
            if (string.IsNullOrEmpty(c.Workflow) || c.Workflow.Contains(',')) errors["columns"] = ["each column needs one workflow id"];
            else if (kind is null) errors["columns"] = [$"kind: {string.Join(", ", SubjectJoin.Kinds)}"];
            else if (kind != JoinKind.Count && string.IsNullOrEmpty(c.Field)) errors["columns"] = ["each column but count needs a field"];
            else columns.Add(new JoinColumn(c.Name is { Length: > 0 } n ? n : $"{c.Workflow}.{c.Kind}{(kind == JoinKind.Count ? "" : "." + c.Field)}",
                c.Workflow, kind.Value, kind == JoinKind.Count ? "" : c.Field!));
        }
        if (errors.Count == 0 && columns.Select(c => c.Name).Distinct(StringComparer.Ordinal).Count() != columns.Count) errors["columns"] = ["names must be unique"];
        int sort = -1;
        if (q.Sort is { Length: > 0 } sortName && sortName != "subject" && (sort = columns.FindIndex(c => c.Name == sortName)) < 0 && errors.Count == 0)
        {
            errors["sort"] = ["subject or a column name"];
        }
        int group = -1;
        if (q.GroupBy is { Length: > 0 } groupName && (group = columns.FindIndex(c => c.Name == groupName)) < 0 && errors.Count == 0)
        {
            errors["groupBy"] = ["a column name"];
        }
        else if (group >= 0 && columns[group].Kind != JoinKind.Dimension && errors.Count == 0)
        {
            errors["groupBy"] = ["a column of kind dimension"];
        }
        int group2 = -1;
        if (q.GroupBy2 is { Length: > 0 } group2Name && errors.Count == 0)
        {
            if (group < 0) errors["groupBy2"] = ["needs groupBy"];
            else if ((group2 = columns.FindIndex(c => c.Name == group2Name)) < 0) errors["groupBy2"] = ["a column name"];
            else if (columns[group2].Kind != JoinKind.Dimension) errors["groupBy2"] = ["a column of kind dimension"];
            else if (group2 == group) errors["groupBy2"] = ["a different column than groupBy"];
        }
        if (q.Top is { } topN && errors.Count == 0)
        {
            if (topN is < 1 or > 100) errors["top"] = ["1-100"];
            else if (group < 0) errors["top"] = ["needs groupBy"];
            else if (sort < 0 || columns[sort].Kind == JoinKind.Dimension) errors["top"] = ["needs sort: a numeric column"];
        }
        var where = new List<JoinCondition>();
        if (q.Where is { Count: > 12 }) errors["where"] = ["at most 12 conditions"];
        foreach (JoinWhereRequest w in q.Where ?? [])
        {
            if (errors.ContainsKey("where")) break;
            int column = columns.FindIndex(c => c.Name == w.Column);
            bool hasValues = w.Values is { Count: > 0 };
            if (column < 0) errors["where"] = ["each condition names a column of the request"];
            else if (w.Values is { Count: > 200 }) errors["where"] = ["at most 200 values in a condition"];
            else if (!hasValues && w.Min is null && w.Max is null) errors["where"] = ["each condition needs values, min or max"];
            else if (w.Min is { } lo && w.Max is { } hi && hi < lo) errors["where"] = ["max must not be below min"];
            else where.Add(new JoinCondition(w.Column!, w.Values, w.Min, w.Max));
        }
        int page = q.Page ?? 1, size = q.PageSize ?? 100;
        if (page < 1) errors["page"] = ["1 or more"];
        if (size is < 1 or > 500) errors["pageSize"] = ["1-500"];
        if (q.From is not null && q.To is not null && q.To <= q.From) errors["to"] = ["must be after from"];
        if (errors.Count > 0) return TypedResults.ValidationProblem(errors);
        try
        {
            JoinPage result = await join.JoinAsync(columns, q.From, q.To, sort, q.Desc ?? false, page, size, ct, group, q.Subject, group2, q.Top ?? 0, where);
            return TypedResults.Ok(new JoinDto(result.SubjectField,
                [.. columns.Select(c => new JoinColumnDto(c.Name, c.Workflow, c.Kind.ToString().ToLowerInvariant(), c.Field))],
                [.. result.Items.Select(r => new JoinRowDto(r.Subject, columns.Select((c, i) => (c.Name, r.Values[i])).ToDictionary(x => x.Name, x => x.Item2)))],
                page, size, result.Total, result.Matched, [.. result.Workflows.Select(w => new JoinWorkflowDto(w.Workflow, w.Subjects, w.Missing))],
                result.Groups is null ? null : [.. result.Groups.Select(GroupDto)], result.Overall is null ? null : GroupDto(result.Overall),
                result.Cells is null ? null : [.. result.Cells.Select(c => new JoinCellDto(c.Value, c.Value2, c.Subjects, StatsDto(c.Stats)))],
                result.Cohort is null ? null : new JoinCohortDto(result.Cohort.Subjects, [.. result.Cohort.Groups.Select(g => new JoinCohortGroupDto(g.Value, g.Subjects))])));
        }
        catch (JoinRefused refused)
        {
            return TypedResults.ValidationProblem(refused.Errors);
        }
    }

    private static JoinGroupDto GroupDto(JoinGroup g) => new(g.Value, g.Subjects, StatsDto(g.Stats));

    private static Dictionary<string, JoinStatsDto?> StatsDto(IReadOnlyDictionary<string, JoinStats?> stats) =>
        stats.ToDictionary(x => x.Key, x => x.Value is { } v ? new JoinStatsDto(v.N, v.Mean, v.Median, v.Min, v.Max) : null);

    private static MeasureFilter ToFilter(MeasureQuery q) =>
        new(q.Workflow!, q.Dimension ?? "", q.Measure ?? "", q.From, q.To, q.Search);

    private static async Task<ValidationProblem?> CheckMeasureAsync(MeasureQuery q, MeasureQueries measures, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrEmpty(q.Workflow) || q.Workflow.Contains(','))
        {
            errors["workflow"] = ["one workflow id"];
        }
        if (q.Sort is { Length: > 0 } sort && !MeasureQueries.Sorts.Contains(sort))
        {
            errors["sort"] = [string.Join(", ", MeasureQueries.Sorts)];
        }
        if (errors.Count == 0 && await measures.IsPersonalAsync(ToFilter(q), ct))
        {
            errors["dimension"] = ["personal fields are never counted"];
        }
        return errors.Count > 0 ? TypedResults.ValidationProblem(errors) : null;
    }

    /// <summary>The rules of a workflow (or of all) from the latest revision, plus rules that only have results.</summary>
    private static async Task<Ok<IReadOnlyList<RuleDto>>> ListRules(string? workflow, RuleQueries rules, CancellationToken ct) =>
        TypedResults.Ok<IReadOnlyList<RuleDto>>([.. (await rules.ListAsync(workflow, ct)).Select(RuleDto.From)]);

    /// <summary>Instances and durations per rule, and per day, terminal and outcome when asked.</summary>
    private static async Task<Results<Ok<IReadOnlyList<RuleTotalDto>>, ValidationProblem>> RuleTotals(
        [AsParameters] RuleQuery q, RuleQueries rules, CancellationToken ct)
    {
        var errors = RuleErrors(q, needRange: false);
        string[] by = (q.By ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (by.Any(b => b is not ("day" or "terminal" or "outcome" or "workflow"))) errors["by"] = ["workflow, day, terminal, outcome, comma-separated"];
        if (errors.Count > 0) return TypedResults.ValidationProblem(errors);
        IReadOnlyList<RuleTotal> totals = await rules.TotalsAsync(q.ToFilter(), by.Contains("day"), by.Contains("terminal"), by.Contains("outcome"), ct, by.Contains("workflow"));
        return TypedResults.Ok<IReadOnlyList<RuleTotalDto>>([.. totals.Select(t => new RuleTotalDto(
            t.Rule, t.Day, t.Terminal, t.Outcome, t.Count, t.Runs, RuleDurationsDto.From(t.Durations), t.FirstTs, t.LastTs, t.Workflow))]);
    }

    /// <summary>Instances per time bucket of their first step, split by outcome or terminal.</summary>
    private static async Task<Results<Ok<RowHistogramDto>, ValidationProblem, StatusCodeHttpResult>> RuleHistogram(
        [AsParameters] RuleQuery q, RuleQueries rules, ChartCache cache, HttpContext http, CancellationToken ct)
    {
        var errors = RuleErrors(q, needRange: true);
        if (q.MaxSeries is < 1 or > RuleQueries.MaxSeries) errors["maxSeries"] = [$"1-{RuleQueries.MaxSeries}"];
        RuleSplit? split = q.By switch
        {
            null or "" => RuleSplit.None,
            "outcome" => RuleSplit.Outcome,
            "terminal" => RuleSplit.Terminal,
            _ => null,
        };
        if (split is null) errors["by"] = ["outcome, terminal or empty"];
        if (errors.Count > 0) return TypedResults.ValidationProblem(errors);

        string etag = cache.ETag(http.Request);
        if (ChartCache.NotModified(http, etag)) return TypedResults.StatusCode(StatusCodes.Status304NotModified);
        return TypedResults.Ok(await cache.GetAsync(etag, async () =>
        {
            RowHistogram h = await rules.HistogramAsync(q.ToFilter(), q.Buckets ?? 200, split!.Value, q.MaxSeries ?? 8, ct);
            return new RowHistogramDto(h.Start, h.BucketSeconds, h.Buckets, h.Total,
                h.Series.Select(s => new HistogramSeriesDto(s.Key, s.Total, s.Counts)).ToList());
        }));
    }

    /// <summary>Duration statistics per time bucket of the instances' first step.</summary>
    private static async Task<Results<Ok<RuleDurationSeriesDto>, ValidationProblem, StatusCodeHttpResult>> RuleDurations(
        [AsParameters] RuleQuery q, RuleQueries rules, ChartCache cache, HttpContext http, CancellationToken ct)
    {
        var errors = RuleErrors(q, needRange: true);
        if (errors.Count > 0) return TypedResults.ValidationProblem(errors);

        string etag = cache.ETag(http.Request);
        if (ChartCache.NotModified(http, etag)) return TypedResults.StatusCode(StatusCodes.Status304NotModified);
        return TypedResults.Ok(await cache.GetAsync(etag, async () =>
        {
            RuleDurationSeries d = await rules.DurationsAsync(q.ToFilter(), q.Buckets ?? 200, ct);
            return new RuleDurationSeriesDto(d.Start, d.BucketSeconds, d.Buckets, [.. d.Points.Select(RuleDurationsDto.From)]);
        }));
    }

    /// <summary>
    /// A rule's results in one answer (docs/features/rules.md): how many cases, how long, how much of the time, per group,
    /// over time, and the longest ones. The same shape for event rules and condition rules.
    /// </summary>
    private static async Task<Results<Ok<RuleResultDto>, NotFound, ValidationProblem, StatusCodeHttpResult>> RuleResultsOf(
        [AsParameters] RuleResultQuery q, RuleQueries rules, RuleResults results, ChartCache cache, HttpContext http, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrEmpty(q.Workflow) || q.Workflow.Contains(',')) errors["workflow"] = ["one workflow id"];
        if (!RuleNames.IsValid(q.Rule)) errors["rule"] = ["a rule name"];
        if (q.From is not null && q.To is not null && q.To <= q.From) errors["to"] = ["must be after from"];
        if (q.Items is < 1 or > 500) errors["items"] = ["1-500"];
        if (q.Groups is < 1 or > 200) errors["groups"] = ["1-200"];
        if (RowFilters.Errors(q.Filters) is { } bad) errors["filters"] = bad;
        if (errors.Count > 0) return TypedResults.ValidationProblem(errors);
        if (await rules.FindAsync(q.Workflow!, q.Rule!, ct) is not { } rule) return TypedResults.NotFound();
        IReadOnlyList<string> fields = RuleResults.FilterFields(rule);
        if (RowFilters.Read(q.Filters).FirstOrDefault(f => !fields.Contains(f.Field)) is { } unknown)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]>
                { ["filters"] = [$"rule '{rule.Name}' has no field '{unknown.Field}'; it has {string.Join(", ", fields)}"] });
        }

        // The rule is part of the question: its limits and wording can change without new rows.
        string etag = $"{cache.ETag(http.Request).TrimEnd('"')}-{Hash(rule.Config)}\"";
        if (ChartCache.NotModified(http, etag)) return TypedResults.StatusCode(StatusCodes.Status304NotModified);
        try
        {
            return TypedResults.Ok(await cache.GetAsync(etag, async () => RuleResultDto.Of(await results.LoadAsync(rule, q.ToFilter(), ct))));
        }
        catch (Fbmcp.Api.Core.Query.QueryRefusedException ex)
        {
            return TypedResults.ValidationProblem(ex.Errors);
        }
    }

    private static string Hash(string text) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)).AsSpan(0, 8));

    /// <summary>What a condition rule would find in the stored rows, before it is saved. Stores nothing.</summary>
    private static async Task<Results<Ok<RulePreviewDto>, ValidationProblem>> PreviewRule(
        RulePreviewRequest body, RuleResults results, FbmcpDbContext db, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        var config = new JsonObject { ["rules"] = new JsonObject { ["conditions"] = new JsonArray(body.Condition.DeepClone()) } };
        RuleInfo? rule = RuleQueries.FromConfig(body.Workflow, config.ToJsonString()).FirstOrDefault();
        if (rule is null) errors["condition"] = ["a name, a field (unless agg is count) and a start limit with op and value"];
        if (!await db.Workflows.AsNoTracking().AnyAsync(w => w.Id == body.Workflow, ct)) errors["workflow"] = ["unknown workflow"];
        if (body.From is not null && body.To is not null && body.To <= body.From) errors["to"] = ["must be after from"];
        if (errors.Count > 0) return TypedResults.ValidationProblem(errors);
        try
        {
            RuleResult r = await results.LoadAsync(rule!, new RuleResultFilter(body.From, body.To, null, []), ct);
            return TypedResults.Ok(new RulePreviewDto(RuleDto.From(rule!), RuleResultDto.Of(r)));
        }
        catch (Fbmcp.Api.Core.Query.QueryRefusedException ex)
        {
            return TypedResults.ValidationProblem(ex.Errors);
        }
    }

    private static Dictionary<string, string[]> RuleErrors(RuleQuery q, bool needRange)
    {
        var errors = new Dictionary<string, string[]>();
        if (q.Rule is not null && !RuleNames.IsValid(q.Rule)) errors["rule"] = ["a rule name"];
        if (q.Outcome is not null && !RuleOutcomes.All.Contains(q.Outcome)) errors["outcome"] = ["completed, failed, timeout, abandoned or open"];
        if (needRange && q.From is null) errors["from"] = ["required"];
        if (needRange && q.To is null) errors["to"] = ["required"];
        if (q.From is not null && q.To is not null && q.To <= q.From) errors["to"] = ["must be after from"];
        if (q.Buckets is < 1 or > RuleQueries.MaxBuckets) errors["buckets"] = [$"1-{RuleQueries.MaxBuckets}"];
        return errors;
    }

    private static async Task<Results<Ok<QueryResponseDto>, ValidationProblem>> RunAnalyticalQuery(
        QueryRequestDto body,
        Fbmcp.Api.Core.Query.IAnalyticalQueryEngine engine,
        ChartCache cache,
        HttpContext http,
        CancellationToken ct)
    {
        byte[] hash = System.Security.Cryptography.SHA256.HashData(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(body));
        string cacheKey = $"{cache.ETag(http.Request)}:{Convert.ToHexString(hash)}";
        try
        {
            QueryResponseDto dto = await cache.GetAsync(cacheKey, async () =>
                QueryResponseDto.From(await engine.ExecuteAsync(body.ToCore(), ct)));
            return TypedResults.Ok(dto);
        }
        catch (Fbmcp.Api.Core.Query.QueryRefusedException ex)
        {
            return TypedResults.ValidationProblem(ex.Errors);
        }
    }
}
