// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Fbmcp.Api.Core.Configs;
using Fbmcp.Api.Core.Licensing;
using Fbmcp.Api.Core.Measures;
using Fbmcp.Api.Core.Runtime;
using Fbmcp.Api.Core.Search;
using Fbmcp.Api.Core.Segments;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace Fbmcp.Api.Core.Query;

internal sealed class PostgresFc2QueryEngine(
    FbmcpDbContext db,
    Datasets datasets,
    SegmentQuery segments,
    ExecutionContextGate? gate = null,
    EntitlementPolicy? entitlements = null) : IAnalyticalQueryEngine
{
    public Task<QueryResponse> ExecuteAsync(QueryRequest request, CancellationToken ct) => ExecuteAsync(request, unpaged: false, ct);

    /// <summary>The same query with every group in one page, for readers inside fbmcp-c. Same checks; page and page size are not used.</summary>
    public Task<QueryResponse> ExecuteUnpagedAsync(QueryRequest request, CancellationToken ct) => ExecuteAsync(request, unpaged: true, ct);

    private async Task<QueryResponse> ExecuteAsync(QueryRequest request, bool unpaged, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        gate?.RequireExecutionTag(LicenseProducts.FbmcpC);
        entitlements?.RequireEntitlement("segment.search.enabled");

        var sw = Stopwatch.StartNew();
        QueryValidator.ValidateShape(request);

        string[] workflows = QueryValidator.AllWorkflows(request);
        Dictionary<string, JsonObject?> datasetOf = await datasets.OfAsync(workflows, ct);
        Dictionary<string, HashSet<string>> personal = await datasets.PersonalAsync(workflows, ct);
        QueryValidator.ValidatePrivacy(request, personal, datasetOf);
        if (unpaged) request = request with { Page = 1, PageSize = int.MaxValue };

        IReadOnlyList<QueryGroupBy> groupBy = request.GroupBy ?? [];
        IReadOnlyList<QueryMetric> metrics = request.Metrics is { Count: > 0 }
            ? request.Metrics
            : [new QueryMetric(null, "count", "count")];
        IReadOnlyList<QueryFilter> filters = request.Filters ?? [];

        if (CanUseRollup(request, filters, groupBy, metrics, datasetOf.GetValueOrDefault(request.Workflow)))
        {
            QueryResponse? rollup = await TryExecuteRollupAsync(request, groupBy, metrics, sw, ct);
            if (rollup is not null) return rollup;
        }

        return await ExecuteFc2ScanAsync(request, datasetOf, filters, groupBy, metrics, sw, ct);
    }

    private static bool CanUseRollup(
        QueryRequest req,
        IReadOnlyList<QueryFilter> filters,
        IReadOnlyList<QueryGroupBy> groupBy,
        IReadOnlyList<QueryMetric> metrics,
        JsonObject? dataset)
    {
        if (req.Workflows is { Count: > 0 } || filters.Count > 0 || req.Top is not null) return false;
        if (groupBy.Count > 1) return false;
        if (req.Time?.From is { } f && f.ToUniversalTime().TimeOfDay != TimeSpan.Zero) return false;
        if (req.Time?.To is { } t && t.ToUniversalTime().TimeOfDay != TimeSpan.Zero) return false;

        Dictionary<string, string> roles = TileFields.RolesOf(dataset);
        if (groupBy.Count == 1)
        {
            QueryGroupBy g = groupBy[0];
            if (!string.IsNullOrEmpty(g.Workflow) && g.Workflow != req.Workflow) return false;
            if (g.Field == "@time") return false;
            if (g.Field != "@source" && roles.GetValueOrDefault(g.Field) != "dimension") return false;
        }

        foreach (QueryMetric m in metrics)
        {
            if (m.Agg is "first" or "last") return false;
            if (m.Agg == "count" && string.IsNullOrEmpty(m.Field)) continue;
            if (string.IsNullOrEmpty(m.Field) || roles.GetValueOrDefault(m.Field) != "measure") return false;
            if (m.Agg == "ratio" && (string.IsNullOrEmpty(m.Denominator) || roles.GetValueOrDefault(m.Denominator) != "measure"))
                return false;
        }
        return true;
    }

    private async Task<QueryResponse?> TryExecuteRollupAsync(
        QueryRequest req,
        IReadOnlyList<QueryGroupBy> groupBy,
        IReadOnlyList<QueryMetric> metrics,
        Stopwatch sw,
        CancellationToken ct)
    {
        DateOnly? fromDay = req.Time?.From is { } f ? DateOnly.FromDateTime(f.UtcDateTime) : null;
        DateOnly? toDay = req.Time?.To is { } t ? DateOnly.FromDateTime(t.UtcDateTime) : null;
        string? fromStr = fromDay?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        string? toStr = toDay?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        string dim = groupBy.Count == 1 ? groupBy[0].Field : "";

        // Ensure rollups actually exist for this workflow; otherwise fall back to FC2 scan cleanly.
        bool anyMeasures = await db.RunMeasures.AsNoTracking().AnyAsync(m => m.Workflow == req.Workflow, ct);
        if (!anyMeasures) return null;

        string[] distinctMeasureFields = [.. metrics
            .SelectMany(m => m.Agg == "ratio"
                ? new[] { m.Field!, m.Denominator! }
                : new[] { m.Agg == "count" && string.IsNullOrEmpty(m.Field) ? "" : m.Field! })
            .Distinct(StringComparer.Ordinal)];
        bool needSketches = metrics.Any(m => m.Agg is "p10" or "p25" or "p50" or "p75" or "p90" or "p95");

        List<RollupAggRow> rows = await db.Database.SqlQuery<RollupAggRow>($"""
            SELECT
                m.value AS "Value",
                m.measure AS "Measure",
                sum(m.n)::bigint AS "N",
                sum(m.sum)::float8 AS "Sum",
                min(m.min) AS "Min",
                max(m.max) AS "Max"
            FROM run_measures m
            WHERE m.workflow = {req.Workflow}
              AND m.dimension = {dim}
              AND m.measure = ANY({distinctMeasureFields})
              AND ({fromStr}::text IS NULL OR (m.day <> '' AND m.day >= {fromStr}::text))
              AND ({toStr}::text IS NULL OR (m.day <> '' AND m.day < {toStr}::text))
            GROUP BY m.value, m.measure
            """).ToListAsync(ct);

        List<RollupAggRow> overallRows = dim.Length == 0 ? rows : await db.Database.SqlQuery<RollupAggRow>($"""
            SELECT
                '' AS "Value",
                m.measure AS "Measure",
                sum(m.n)::bigint AS "N",
                sum(m.sum)::float8 AS "Sum",
                min(m.min) AS "Min",
                max(m.max) AS "Max"
            FROM run_measures m
            WHERE m.workflow = {req.Workflow}
              AND m.dimension = ''
              AND m.measure = ANY({distinctMeasureFields})
              AND ({fromStr}::text IS NULL OR (m.day <> '' AND m.day >= {fromStr}::text))
              AND ({toStr}::text IS NULL OR (m.day <> '' AND m.day < {toStr}::text))
            GROUP BY m.measure
            """).ToListAsync(ct);

        Dictionary<(string Val, string Measure), MeasureSketch>? sketches = null;
        if (needSketches)
        {
            string[] sketchFields = [.. metrics.Where(m => m.Agg is "p10" or "p25" or "p50" or "p75" or "p90" or "p95").Select(m => m.Field!).Distinct(StringComparer.Ordinal)];
            sketches = [];
            List<RollupSketchRow> srows = await db.Database.SqlQuery<RollupSketchRow>($"""
                SELECT m.value AS "Value", m.measure AS "Measure", m.sketch::text AS "Sketch"
                FROM run_measures m
                WHERE m.workflow = {req.Workflow}
                  AND (m.dimension = {dim} OR m.dimension = '')
                  AND m.measure = ANY({sketchFields})
                  AND m.sketch IS NOT NULL
                  AND ({fromStr}::text IS NULL OR (m.day <> '' AND m.day >= {fromStr}::text))
                  AND ({toStr}::text IS NULL OR (m.day <> '' AND m.day < {toStr}::text))
                """).ToListAsync(ct);
            foreach (RollupSketchRow sr in srows)
            {
                if (MeasureSketch.Parse(sr.Sketch) is not { } ms) continue;
                var key = (sr.Value, sr.Measure);
                if (sketches.TryGetValue(key, out MeasureSketch? dst)) dst.Merge(ms);
                else sketches[key] = ms;
            }
        }

        string[] groupCols = dim.Length == 0 ? [] : [dim];
        string[] metricCols = [.. metrics.Select(QueryValidator.AliasOf)];

        var byGroup = new Dictionary<string, Dictionary<string, RollupAggRow>>(StringComparer.Ordinal);
        foreach (RollupAggRow r in rows)
        {
            if (!byGroup.TryGetValue(r.Value, out var map)) byGroup[r.Value] = map = new(StringComparer.Ordinal);
            map[r.Measure] = r;
        }

        var materialized = new List<(string? Key, long Count, Dictionary<string, double?> Values)>(byGroup.Count);
        foreach ((string key, var map) in byGroup)
        {
            long count = map.TryGetValue("", out RollupAggRow? cntRow)
                ? cntRow.N
                : (map.Count > 0 ? map.Values.Max(v => v.N) : 0);
            var vals = new Dictionary<string, double?>(metrics.Count, StringComparer.Ordinal);
            for (int m = 0; m < metrics.Count; m++)
            {
                QueryMetric spec = metrics[m];
                string mf = spec.Agg == "count" && string.IsNullOrEmpty(spec.Field) ? "" : spec.Field!;
                map.TryGetValue(mf, out RollupAggRow? mr);
                RollupAggRow? dr = null;
                if (spec.Agg == "ratio" && spec.Denominator is { Length: > 0 } df) map.TryGetValue(df, out dr);
                MeasureSketch? sk = null;
                sketches?.TryGetValue((key, mf), out sk);
                vals[metricCols[m]] = EvalRollupMetric(spec, mr, count, sk, dr);
            }
            materialized.Add((dim.Length == 0 ? null : key, count, vals));
        }

        string sortKey = string.IsNullOrEmpty(req.SortBy) ? metricCols[0] : req.SortBy;
        List<(string? Key, long Count, Dictionary<string, double?> Values)> sorted = SortMaterialized(
            materialized, groupCols.Length, sortKey, req.Desc);

        int totalGroups = sorted.Count;
        List<QueryResultRow> pageRows = [.. sorted
            .Skip((req.Page - 1) * req.PageSize)
            .Take(req.PageSize)
            .Select(x => new QueryResultRow(groupCols.Length == 0 ? [] : [x.Key], x.Values, x.Count))];

        var overallMap = overallRows.ToDictionary(r => r.Measure, StringComparer.Ordinal);
        long totalRows = overallMap.TryGetValue("", out RollupAggRow? totRow)
            ? totRow.N
            : (overallMap.Count > 0 ? overallMap.Values.Max(v => v.N) : 0);
        var overallVals = new Dictionary<string, double?>(metrics.Count, StringComparer.Ordinal);
        for (int m = 0; m < metrics.Count; m++)
        {
            QueryMetric spec = metrics[m];
            string mf = spec.Agg == "count" && string.IsNullOrEmpty(spec.Field) ? "" : spec.Field!;
            overallMap.TryGetValue(mf, out RollupAggRow? mr);
            RollupAggRow? dr = null;
            if (spec.Agg == "ratio" && spec.Denominator is { Length: > 0 } df) overallMap.TryGetValue(df, out dr);
            MeasureSketch? sk = null;
            sketches?.TryGetValue(("", mf), out sk);
            overallVals[metricCols[m]] = EvalRollupMetric(spec, mr, totalRows, sk, dr);
        }

        return new QueryResponse(groupCols, metricCols, pageRows, overallVals, totalRows, totalGroups, req.Page, req.PageSize, "rollup", sw.ElapsedMilliseconds);
    }

    private static double? EvalRollupMetric(QueryMetric spec, RollupAggRow? r, long groupRows, MeasureSketch? sketch, RollupAggRow? denom = null)
    {
        if (spec.Agg == "count")
        {
            return string.IsNullOrEmpty(spec.Field) ? groupRows : (r?.N ?? 0);
        }
        if (spec.Agg == "ratio")
        {
            return denom is { N: > 0 } && denom.Sum != 0 ? (r?.Sum ?? 0) / denom.Sum : null;
        }
        if (r is null || r.N == 0) return null;
        return spec.Agg switch
        {
            "sum" => r.Sum,
            "avg" => r.Sum / r.N,
            "min" => r.Min,
            "max" => r.Max,
            "p10" => sketch?.Quantile(0.10),
            "p25" => sketch?.Quantile(0.25),
            "p50" => sketch?.Quantile(0.50),
            "p75" => sketch?.Quantile(0.75),
            "p90" => sketch?.Quantile(0.90),
            "p95" => sketch?.Quantile(0.95),
            _ => null,
        };
    }

    private static List<(string? Key, long Count, Dictionary<string, double?> Values)> SortMaterialized(
        List<(string? Key, long Count, Dictionary<string, double?> Values)> list, int groupCols, string sortKey, bool desc)
    {
        if (groupCols > 0 && sortKey == "group0")
        {
            return desc
                ? [.. list.OrderByDescending(x => x.Key, StringComparer.Ordinal)]
                : [.. list.OrderBy(x => x.Key is null ? 1 : 0).ThenBy(x => x.Key, StringComparer.Ordinal)];
        }
        return desc
            ? [.. list.OrderByDescending(x => x.Values.GetValueOrDefault(sortKey) ?? double.NegativeInfinity).ThenBy(x => x.Key, StringComparer.Ordinal)]
            : [.. list.OrderBy(x => x.Values.GetValueOrDefault(sortKey) ?? double.PositiveInfinity).ThenBy(x => x.Key, StringComparer.Ordinal)];
    }

    private async Task<QueryResponse> ExecuteFc2ScanAsync(
        QueryRequest req,
        Dictionary<string, JsonObject?> datasetOf,
        IReadOnlyList<QueryFilter> filters,
        IReadOnlyList<QueryGroupBy> groupBy,
        IReadOnlyList<QueryMetric> metrics,
        Stopwatch sw,
        CancellationToken ct)
    {
        string[] primaryWorkflows = req.Workflows is { Count: > 0 } wfs ? [.. wfs.Distinct(StringComparer.Ordinal)] : [req.Workflow];
        string? primarySubj = QueryValidator.SubjectField(datasetOf.GetValueOrDefault(req.Workflow));

        // Resolve any cross-workflow filters / groupBy dimensions via run_subject_dims.
        var linkedMaps = new Dictionary<(string Workflow, string Field), Dictionary<string, string>>(new LinkedKeyComparer());
        foreach (QueryFilter f in filters)
        {
            if (f.Workflow is { Length: > 0 } fw && fw != req.Workflow)
            {
                await EnsureLinkedAsync(linkedMaps, fw, f.Field, ct);
            }
        }
        foreach (QueryGroupBy g in groupBy)
        {
            if (g.Workflow is { Length: > 0 } gw && gw != req.Workflow)
            {
                await EnsureLinkedAsync(linkedMaps, gw, g.Field, ct);
            }
        }

        // Push @source eq filter and JSON-compatible eq filters into CompiledFilter for Postgres index pruning.
        string? sourceEq = filters.FirstOrDefault(f => (f.Workflow is null || f.Workflow == req.Workflow) && f.Field == "@source" && f.Op == "eq")?.Value;
        var eqAttrs = new JsonObject();
        foreach (QueryFilter f in filters)
        {
            if ((f.Workflow is null || f.Workflow == req.Workflow) && f.Field is not ("@source" or "@time") && f.Op == "eq" && f.Value is not null)
            {
                eqAttrs[f.Field] = f.Value;
            }
        }

        var rowFilter = new RowFilter
        {
            Workflow = string.Join(',', primaryWorkflows),
            From = req.Time?.From,
            To = req.Time?.To,
            Terminal = sourceEq,
            Attrs = eqAttrs.Count > 0 ? eqAttrs.ToJsonString() : null,
        };
        CompiledFilter cf = await segments.CompileAsync(rowFilter, ct);

        // Precompute exact time bucket resolution.
        string timeBucket = ResolveBucket(
            req.Time?.Bucket ?? groupBy.FirstOrDefault(g => g.Field == "@time")?.Bucket,
            req.Time?.From, req.Time?.To);

        var neededFields = new HashSet<string>(StringComparer.Ordinal);
        if (linkedMaps.Count > 0 && primarySubj is not null) neededFields.Add(primarySubj);
        foreach (QueryFilter f in filters)
        {
            if ((f.Workflow is null || f.Workflow == req.Workflow) && f.Field is not ("@source" or "@time"))
                neededFields.Add(f.Field);
        }
        foreach (QueryGroupBy g in groupBy)
        {
            if ((g.Workflow is null || g.Workflow == req.Workflow) && g.Field is not ("@source" or "@time"))
                neededFields.Add(g.Field);
        }
        foreach (QueryMetric m in metrics)
        {
            if (!string.IsNullOrEmpty(m.Field)) neededFields.Add(m.Field);
        }

        bool needTime = req.Time?.From is not null || req.Time?.To is not null
            || groupBy.Any(g => g.Field == "@time")
            || metrics.Any(m => m.Agg is "first" or "last");

        QueryFilter[] sameWorkflowRange = [.. filters.Where(f => (f.Workflow is null || f.Workflow == req.Workflow) && f.Op == "range")];
        bool needSketches = metrics.Any(m => m.Agg is "p10" or "p25" or "p50" or "p75" or "p90" or "p95");
        bool needFirstLast = metrics.Any(m => m.Agg is "first" or "last");

        var master = new QueryAccumulator(metrics.Count, needSketches, needFirstLast);

        await segments.ScanProjectedAsync(
            cf,
            extra: null,
            needsDecode: s => SegmentCouldMatch(s, filters, req.Workflow),
            needAttrs: s => NeededIndices(s.Attrs, neededFields),
            needTime: needTime,
            needMeta: false,
            needRaw: false,
            decodeTextForNumeric: false,
            body: (s, d) =>
            {
                if (d is null) return true;
                string sourceTerminal = segments.Catalog.Source(s.SourceKey)?.Terminal ?? "";
                var local = new QueryAccumulator(metrics.Count, needSketches, needFirstLast);
                ScanSegment(
                    d, s.SegId, s.Workflow, sourceTerminal,
                    cf.FromNs, cf.ToNs, timeBucket,
                    filters, groupBy, metrics, primarySubj, linkedMaps,
                    local);
                if (local.TotalRows > 0)
                {
                    lock (master) master.Merge(local);
                }
                return true;
            },
            ct: ct,
            decodeFilter: sameWorkflowRange.Length > 0
                ? s => ZoneMapsMatch(s.Data!, s.Attrs, filters, req.Workflow)
                : null);

        string[] groupCols = [.. groupBy.Select(g => string.IsNullOrEmpty(g.Workflow) || g.Workflow == req.Workflow ? g.Field : $"{g.Workflow}.{g.Field}")];
        string[] metricCols = [.. metrics.Select(QueryValidator.AliasOf)];

        QueryResultRow[] allGroupRows = master.BuildRows(groupCols.Length, metricCols, metrics);
        IOrderedEnumerable<QueryResultRow> ordered = SortResultRows(allGroupRows, req.SortBy ?? metricCols[0], req.Desc);
        List<QueryResultRow> sorted = [.. ordered];

        QueryCohortResult? cohort = req.Top is { } top
            ? BuildCohort(allGroupRows, top, groupCols.Length)
            : null;

        List<QueryResultRow> pageRows = [.. sorted.Skip((req.Page - 1) * req.PageSize).Take(req.PageSize)];
        Dictionary<string, double?> overall = master.BuildOverall(metricCols, metrics);

        return new QueryResponse(
            groupCols, metricCols, pageRows, overall,
            master.TotalRows, sorted.Count, req.Page, req.PageSize,
            "fc2-scan", sw.ElapsedMilliseconds, cohort);
    }

    private async Task EnsureLinkedAsync(
        Dictionary<(string Workflow, string Field), Dictionary<string, string>> linkedMaps,
        string workflow, string field, CancellationToken ct)
    {
        var key = (workflow, field);
        if (linkedMaps.ContainsKey(key)) return;

        List<SubjectDimQueryRow> mat = await db.Database.SqlQuery<SubjectDimQueryRow>($"""
            SELECT subject AS "Subject", value AS "Value", sum(n)::bigint AS "N"
            FROM run_subject_dims
            WHERE workflow = {workflow} AND dimension = {field}
            GROUP BY subject, value
            """).ToListAsync(ct);

        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (mat.Count > 0)
        {
            var best = new Dictionary<string, (string Val, long N)>(StringComparer.Ordinal);
            foreach (var r in mat)
            {
                if (!best.TryGetValue(r.Subject, out var cur) || r.N > cur.N || (r.N == cur.N && string.CompareOrdinal(r.Value, cur.Val) < 0))
                    best[r.Subject] = (r.Value, r.N);
            }
            foreach ((string s, var v) in best) map[s] = v.Val;
        }

        linkedMaps[key] = map;
    }

    internal static bool SegmentCouldMatch(SegRow s, IReadOnlyList<QueryFilter> filters, string primaryWorkflow)
    {
        foreach (QueryFilter f in filters)
        {
            if (f.Workflow is { Length: > 0 } fw && fw != primaryWorkflow) continue;
            if (f.Field is "@source" or "@time") continue;
            if (f.Op == "in" && f.Values is { Count: > 0 } vals)
            {
                if (!s.OpenAttrs.Contains(f.Field, StringComparer.Ordinal))
                {
                    bool anyTag = false;
                    foreach (string v in vals)
                    {
                        if (s.Tags.Contains(SegmentMeta.Tag(f.Field, v), StringComparer.Ordinal)) { anyTag = true; break; }
                    }
                    if (!anyTag) return false;
                }
            }
            if (f.Op == "notNull" || f.Op == "range")
            {
                if (Array.IndexOf(s.Attrs, f.Field) < 0) return false;
            }
        }
        return true;
    }

    internal static bool ZoneMapsMatch(ReadOnlySpan<byte> fc2Data, string[] attrs, IReadOnlyList<QueryFilter> filters, string primaryWorkflow)
    {
        foreach (QueryFilter f in filters)
        {
            if (f.Op != "range") continue;
            if (f.Workflow is { Length: > 0 } fw && fw != primaryWorkflow) continue;
            int idx = Array.IndexOf(attrs, f.Field);
            if (idx < 0) return false;
            if (SegmentData.TryPeekBounds(fc2Data, idx, out double segMin, out double segMax))
            {
                if (f.Min is { } min && segMax < min) return false;
                if (f.Max is { } max && segMin > max) return false;
            }
        }
        return true;
    }

    internal static int[] NeededIndices(string[] segAttrs, HashSet<string> neededFields)
    {
        var list = new List<int>(neededFields.Count);
        for (int a = 0; a < segAttrs.Length; a++)
        {
            if (neededFields.Contains(segAttrs[a])) list.Add(a);
        }
        return [.. list];
    }

    internal static void ScanSegment(
        SegmentData d,
        long segId,
        string workflow,
        string sourceTerminal,
        long? fromNs,
        long? toNs,
        string timeBucket,
        IReadOnlyList<QueryFilter> filters,
        IReadOnlyList<QueryGroupBy> groupBy,
        IReadOnlyList<QueryMetric> metrics,
        string? primarySubjField,
        IReadOnlyDictionary<(string Workflow, string Field), Dictionary<string, string>> linkedMaps,
        QueryAccumulator acc)
    {
        int subjIdx = string.IsNullOrEmpty(primarySubjField) ? -1 : d.AttrIndex(primarySubjField);

        var filterIdx = new int[filters.Count];
        for (int f = 0; f < filters.Count; f++)
        {
            QueryFilter flt = filters[f];
            filterIdx[f] = (flt.Workflow is null || flt.Workflow == workflow) && flt.Field is not ("@source" or "@time")
                ? d.AttrIndex(flt.Field) : -1;
        }
        var groupIdx = new int[groupBy.Count];
        for (int g = 0; g < groupBy.Count; g++)
        {
            QueryGroupBy gb = groupBy[g];
            groupIdx[g] = (gb.Workflow is null || gb.Workflow == workflow) && gb.Field is not ("@source" or "@time")
                ? d.AttrIndex(gb.Field) : -1;
        }
        var metricIdx = new int[metrics.Count];
        var denomIdx = new int[metrics.Count];
        for (int m = 0; m < metrics.Count; m++)
        {
            metricIdx[m] = string.IsNullOrEmpty(metrics[m].Field) ? -1 : d.AttrIndex(metrics[m].Field!);
            denomIdx[m] = string.IsNullOrEmpty(metrics[m].Denominator) ? -1 : d.AttrIndex(metrics[m].Denominator!);
        }

        // Pre-resolve DictString codes for same-workflow eq/in filters on dictionary columns!
        var filterDictAllow = new bool[filters.Count][];
        for (int f = 0; f < filters.Count; f++)
        {
            QueryFilter flt = filters[f];
            int col = filterIdx[f];
            if (col < 0 || !d.IsDictColumn(col)) continue;
            string[] dict = d.DictValues(col)!;
            if (flt.Op is "eq" or "neq" && flt.Value is not null)
            {
                var allow = new bool[dict.Length + 1];
                allow[0] = flt.Op == "neq";
                for (int k = 0; k < dict.Length; k++)
                {
                    bool match = string.Equals(dict[k], flt.Value, StringComparison.Ordinal);
                    allow[k + 1] = flt.Op == "eq" ? match : !match;
                }
                filterDictAllow[f] = allow;
            }
            else if (flt.Op == "in" && flt.Values is { Count: > 0 } vals)
            {
                var allow = new bool[dict.Length + 1];
                for (int k = 0; k < dict.Length; k++)
                {
                    if (vals.Contains(dict[k], StringComparer.Ordinal)) allow[k + 1] = true;
                }
                filterDictAllow[f] = allow;
            }
        }

        // Pre-cache DictValues arrays for dictionary group columns!
        string[]?[] groupDict = new string[]?[groupBy.Count];
        for (int g = 0; g < groupBy.Count; g++)
        {
            if (groupIdx[g] >= 0 && d.IsDictColumn(groupIdx[g])) groupDict[g] = d.DictValues(groupIdx[g]);
        }

        Span<double> rowNumVals = metrics.Count <= 8 ? stackalloc double[metrics.Count] : new double[metrics.Count];
        Span<bool> rowNumPresent = metrics.Count <= 8 ? stackalloc bool[metrics.Count] : new bool[metrics.Count];
        Span<double> rowDenomVals = metrics.Count <= 8 ? stackalloc double[metrics.Count] : new double[metrics.Count];
        Span<bool> rowDenomPresent = metrics.Count <= 8 ? stackalloc bool[metrics.Count] : new bool[metrics.Count];

        for (int i = 0; i < d.Count; i++)
        {
            bool hasTime = d.HasTime(i);
            long ts = hasTime ? d.Ts(i) : 0;
            if (fromNs is { } fns && (!hasTime || ts < fns)) continue;
            if (toNs is { } tns && (!hasTime || ts >= tns)) continue;

            string? subjVal = null;
            bool loadedSubj = false;
            string? GetSubject()
            {
                if (!loadedSubj)
                {
                    loadedSubj = true;
                    if (subjIdx >= 0 && d.AttrTag(subjIdx, i) != SegmentFormat.TagNull)
                        subjVal = Encoding.UTF8.GetString(d.AttrBytes(subjIdx, i));
                }
                return subjVal;
            }

            bool passed = true;
            for (int f = 0; f < filters.Count; f++)
            {
                QueryFilter flt = filters[f];
                if (flt.Workflow is { Length: > 0 } fw && fw != workflow)
                {
                    string? subj = GetSubject();
                    string? linked = subj is not null && linkedMaps.TryGetValue((fw, flt.Field), out var lm)
                        ? lm.GetValueOrDefault(subj) : null;
                    if (!MatchesStringFilter(flt, linked)) { passed = false; break; }
                    continue;
                }
                if (flt.Field == "@source")
                {
                    if (!MatchesStringFilter(flt, sourceTerminal)) { passed = false; break; }
                    continue;
                }
                int col = filterIdx[f];
                if (col < 0)
                {
                    if (flt.Op is not ("isNull" or "neq")) { passed = false; break; }
                    continue;
                }
                if (filterDictAllow[f] is { } allow)
                {
                    if (!allow[d.DictCode(col, i)]) { passed = false; break; }
                    continue;
                }
                if (flt.Op == "range")
                {
                    if (!d.TryGetDouble(col, i, out double num)) { passed = false; break; }
                    if ((flt.Min is { } lo && num < lo) || (flt.Max is { } hi && num > hi)) { passed = false; break; }
                    continue;
                }
                string? cell = d.AttrTag(col, i) == SegmentFormat.TagNull ? null : Encoding.UTF8.GetString(d.AttrBytes(col, i));
                if (!MatchesStringFilter(flt, cell)) { passed = false; break; }
            }
            if (!passed) continue;

            string? k0 = null, k1 = null;
            for (int g = 0; g < groupBy.Count; g++)
            {
                QueryGroupBy gb = groupBy[g];
                string? gv;
                if (gb.Workflow is { Length: > 0 } gw && gw != workflow)
                {
                    string? subj = GetSubject();
                    gv = subj is not null && linkedMaps.TryGetValue((gw, gb.Field), out var lm) ? lm.GetValueOrDefault(subj) : null;
                }
                else if (gb.Field == "@source")
                {
                    gv = sourceTerminal;
                }
                else if (gb.Field == "@time")
                {
                    gv = hasTime ? FormatBucket(ts, gb.Bucket is { Length: > 0 } b && b != "auto" ? b : timeBucket) : null;
                }
                else
                {
                    int col = groupIdx[g];
                    if (col < 0) gv = null;
                    else if (groupDict[g] is { } gd)
                    {
                        int code = d.DictCode(col, i);
                        gv = code == 0 ? null : gd[code - 1];
                    }
                    else
                    {
                        gv = d.AttrTag(col, i) == SegmentFormat.TagNull ? null : Encoding.UTF8.GetString(d.AttrBytes(col, i));
                    }
                }
                if (g == 0) k0 = gv; else k1 = gv;
            }

            for (int m = 0; m < metrics.Count; m++)
            {
                int col = metricIdx[m];
                if (col >= 0 && d.TryGetDouble(col, i, out double mv))
                {
                    rowNumPresent[m] = true;
                    rowNumVals[m] = mv;
                }
                else
                {
                    rowNumPresent[m] = false;
                    rowNumVals[m] = 0;
                }
                int dcol = denomIdx[m];
                if (dcol >= 0 && d.TryGetDouble(dcol, i, out double dv))
                {
                    rowDenomPresent[m] = true;
                    rowDenomVals[m] = dv;
                }
                else
                {
                    rowDenomPresent[m] = false;
                    rowDenomVals[m] = 0;
                }
            }

            long rowId = (segId << SegmentFormat.IdShift) + i;
            acc.Add(k0, k1, hasTime ? ts : 0, rowId, rowNumPresent, rowNumVals, rowDenomPresent, rowDenomVals);
        }
    }

    internal static bool MatchesStringFilter(QueryFilter f, string? val) => f.Op switch
    {
        "isNull" => val is null,
        "notNull" => val is not null,
        "eq" => val is not null && string.Equals(val, f.Value, StringComparison.Ordinal),
        "neq" => !string.Equals(val, f.Value, StringComparison.Ordinal),
        "contains" => val is not null && f.Value is not null && val.Contains(f.Value, StringComparison.OrdinalIgnoreCase),
        "in" => val is not null && f.Values is not null && f.Values.Contains(val, StringComparer.Ordinal),
        _ => false,
    };

    internal static string ResolveBucket(string? requested, DateTimeOffset? from, DateTimeOffset? to)
    {
        if (requested is { Length: > 0 } r && r != "auto") return r;
        if (from is not { } f || to is not { } t) return "day";
        TimeSpan span = t - f;
        if (span <= TimeSpan.FromHours(3)) return "minute";
        if (span <= TimeSpan.FromDays(4)) return "hour";
        if (span <= TimeSpan.FromDays(90)) return "day";
        if (span <= TimeSpan.FromDays(730)) return "week";
        return "month";
    }

    internal static string FormatBucket(long tsNs, string bucket)
    {
        long ticks = tsNs / 100 + DateTimeOffset.UnixEpoch.Ticks;
        if (ticks <= DateTime.MinValue.Ticks || ticks >= DateTime.MaxValue.Ticks) return "";
        var dt = new DateTimeOffset(ticks, TimeSpan.Zero);
        return bucket switch
        {
            "minute" => dt.ToString("yyyy-MM-ddTHH:mm:00Z", CultureInfo.InvariantCulture),
            "hour" => dt.ToString("yyyy-MM-ddTHH:00:00Z", CultureInfo.InvariantCulture),
            "week" => dt.Date.AddDays(-(((int)dt.DayOfWeek + 6) % 7)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            "month" => dt.ToString("yyyy-MM", CultureInfo.InvariantCulture),
            _ => dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        };
    }

    private static IOrderedEnumerable<QueryResultRow> SortResultRows(QueryResultRow[] rows, string sortKey, bool desc)
    {
        if (sortKey == "group0")
            return desc
                ? rows.OrderByDescending(r => r.Keys.Count > 0 ? r.Keys[0] : null, StringComparer.Ordinal)
                : rows.OrderBy(r => r.Keys.Count > 0 && r.Keys[0] is null ? 1 : 0).ThenBy(r => r.Keys.Count > 0 ? r.Keys[0] : null, StringComparer.Ordinal);
        if (sortKey == "group1")
            return desc
                ? rows.OrderByDescending(r => r.Keys.Count > 1 ? r.Keys[1] : null, StringComparer.Ordinal)
                : rows.OrderBy(r => r.Keys.Count > 1 && r.Keys[1] is null ? 1 : 0).ThenBy(r => r.Keys.Count > 1 ? r.Keys[1] : null, StringComparer.Ordinal);
        return desc
            ? rows.OrderByDescending(r => r.Values.GetValueOrDefault(sortKey) ?? double.NegativeInfinity)
                  .ThenBy(r => r.Keys.Count > 0 ? r.Keys[0] : null, StringComparer.Ordinal)
            : rows.OrderBy(r => r.Values.GetValueOrDefault(sortKey) ?? double.PositiveInfinity)
                  .ThenBy(r => r.Keys.Count > 0 ? r.Keys[0] : null, StringComparer.Ordinal);
    }

    internal static QueryCohortResult BuildCohort(QueryResultRow[] allRows, QueryTop top, int groupCols)
    {
        IOrderedEnumerable<QueryResultRow> ranked = top.Desc
            ? allRows.Where(r => r.Values.GetValueOrDefault(top.Metric) is not null)
                     .OrderByDescending(r => r.Values[top.Metric]!.Value)
            : allRows.Where(r => r.Values.GetValueOrDefault(top.Metric) is not null)
                     .OrderBy(r => r.Values[top.Metric]!.Value);
        QueryResultRow[] taken = [.. ranked.Take(top.Limit)];
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        long nullCount = 0;
        foreach (QueryResultRow r in taken)
        {
            string? k = groupCols > 1 ? r.Keys[1] : r.Keys[0];
            if (k is null) nullCount += r.Count;
            else counts[k] = counts.GetValueOrDefault(k) + r.Count;
        }
        var groups = counts.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => new QueryCohortGroup(kv.Key, kv.Value)).ToList();
        if (nullCount > 0) groups.Add(new QueryCohortGroup(null, nullCount));
        return new QueryCohortResult(taken.Length, groups);
    }

    internal sealed class QueryAccumulator(int metricCount, bool needSketches, bool needFirstLast)
    {
        private readonly GroupBucket _overall = new(metricCount, needSketches, needFirstLast);
        private readonly Dictionary<(string? K0, string? K1), GroupBucket> _groups = new(GroupKeyComparer.Instance);

        public long TotalRows => _overall.Rows;

        public void Add(string? k0, string? k1, long ts, long rowId, ReadOnlySpan<bool> present, ReadOnlySpan<double> vals, ReadOnlySpan<bool> denomPresent = default, ReadOnlySpan<double> denomVals = default)
        {
            _overall.Add(ts, rowId, present, vals, denomPresent, denomVals);
            var key = (k0, k1);
            if (!_groups.TryGetValue(key, out GroupBucket? b))
            {
                b = new GroupBucket(metricCount, needSketches, needFirstLast);
                _groups[key] = b;
            }
            b.Add(ts, rowId, present, vals, denomPresent, denomVals);
        }

        public void Merge(QueryAccumulator other)
        {
            _overall.Merge(other._overall);
            foreach ((var key, GroupBucket src) in other._groups)
            {
                if (_groups.TryGetValue(key, out GroupBucket? dst)) dst.Merge(src);
                else _groups[key] = src;
            }
        }

        public QueryResultRow[] BuildRows(int groupCols, string[] metricCols, IReadOnlyList<QueryMetric> specs)
        {
            var rows = new QueryResultRow[_groups.Count];
            int idx = 0;
            foreach (((string? k0, string? k1), GroupBucket b) in _groups)
            {
                string?[] keys = groupCols switch
                {
                    0 => [],
                    1 => [k0],
                    _ => [k0, k1],
                };
                rows[idx++] = new QueryResultRow(keys, b.ToValues(metricCols, specs), b.Rows);
            }
            return rows;
        }

        public Dictionary<string, double?> BuildOverall(string[] metricCols, IReadOnlyList<QueryMetric> specs) =>
            _overall.ToValues(metricCols, specs);
    }

    internal sealed class GroupBucket(int metricCount, bool needSketches, bool needFirstLast)
    {
        public long Rows;
        private readonly MetricAcc[] _metrics = [.. Enumerable.Range(0, metricCount).Select(_ => new MetricAcc(needSketches, needFirstLast))];

        public void Add(long ts, long rowId, ReadOnlySpan<bool> present, ReadOnlySpan<double> vals, ReadOnlySpan<bool> denomPresent = default, ReadOnlySpan<double> denomVals = default)
        {
            Rows++;
            for (int m = 0; m < _metrics.Length; m++)
            {
                if (present[m]) _metrics[m].Add(vals[m], ts, rowId);
                if (m < denomPresent.Length && denomPresent[m]) _metrics[m].AddDenom(denomVals[m]);
            }
        }

        public void Merge(GroupBucket src)
        {
            Rows += src.Rows;
            for (int m = 0; m < _metrics.Length; m++) _metrics[m].Merge(src._metrics[m]);
        }

        public Dictionary<string, double?> ToValues(string[] metricCols, IReadOnlyList<QueryMetric> specs)
        {
            var dict = new Dictionary<string, double?>(specs.Count, StringComparer.Ordinal);
            for (int m = 0; m < specs.Count; m++)
            {
                dict[metricCols[m]] = _metrics[m].Eval(specs[m].Agg, specs[m].Field, Rows);
            }
            return dict;
        }
    }

    internal sealed class MetricAcc(bool needSketches, bool needFirstLast)
    {
        public long N;
        public double Sum;
        public long DenomN;
        public double DenomSum;
        public double Min = double.MaxValue;
        public double Max = double.MinValue;
        public long FirstTs = long.MaxValue, LastTs = long.MinValue;
        public long FirstId = long.MaxValue, LastId = long.MinValue;
        public double First, Last;
        private MeasureSketch? _sketch = needSketches ? new MeasureSketch() : null;

        public void AddDenom(double v)
        {
            DenomN++;
            DenomSum += v;
        }

        public void Add(double v, long ts, long rowId)
        {
            N++;
            Sum += v;
            if (v < Min) Min = v;
            if (v > Max) Max = v;
            if (needFirstLast)
            {
                if (N == 1 || ts < FirstTs || (ts == FirstTs && rowId < FirstId))
                {
                    FirstTs = ts; FirstId = rowId; First = v;
                }
                if (N == 1 || ts > LastTs || (ts == LastTs && rowId > LastId))
                {
                    LastTs = ts; LastId = rowId; Last = v;
                }
            }
            _sketch?.Add(v);
        }

        public void Merge(MetricAcc src)
        {
            DenomN += src.DenomN;
            DenomSum += src.DenomSum;
            if (src.N == 0) return;
            if (N == 0)
            {
                N = src.N; Sum = src.Sum; Min = src.Min; Max = src.Max;
                FirstTs = src.FirstTs; FirstId = src.FirstId; First = src.First;
                LastTs = src.LastTs; LastId = src.LastId; Last = src.Last;
                if (src._sketch is not null)
                {
                    _sketch ??= new MeasureSketch();
                    _sketch.Merge(src._sketch);
                }
                return;
            }
            N += src.N;
            Sum += src.Sum;
            if (src.Min < Min) Min = src.Min;
            if (src.Max > Max) Max = src.Max;
            if (needFirstLast)
            {
                if (src.FirstTs < FirstTs || (src.FirstTs == FirstTs && src.FirstId < FirstId))
                {
                    FirstTs = src.FirstTs; FirstId = src.FirstId; First = src.First;
                }
                if (src.LastTs > LastTs || (src.LastTs == LastTs && src.LastId > LastId))
                {
                    LastTs = src.LastTs; LastId = src.LastId; Last = src.Last;
                }
            }
            if (src._sketch is not null)
            {
                _sketch ??= new MeasureSketch();
                _sketch.Merge(src._sketch);
            }
        }

        public double? Eval(string agg, string? field, long groupRows)
        {
            if (agg == "count") return string.IsNullOrEmpty(field) ? groupRows : N;
            if (agg == "ratio") return DenomN > 0 && DenomSum != 0 ? Sum / DenomSum : null;
            if (N == 0) return null;
            return agg switch
            {
                "sum" => Sum,
                "avg" => Sum / N,
                "min" => Min,
                "max" => Max,
                "first" => First,
                "last" => Last,
                "p10" => _sketch?.Quantile(0.10),
                "p25" => _sketch?.Quantile(0.25),
                "p50" => _sketch?.Quantile(0.50),
                "p75" => _sketch?.Quantile(0.75),
                "p90" => _sketch?.Quantile(0.90),
                "p95" => _sketch?.Quantile(0.95),
                _ => null,
            };
        }
    }

    private sealed class GroupKeyComparer : IEqualityComparer<(string? K0, string? K1)>
    {
        public static readonly GroupKeyComparer Instance = new();
        public bool Equals((string? K0, string? K1) x, (string? K0, string? K1) y) =>
            string.Equals(x.K0, y.K0, StringComparison.Ordinal) && string.Equals(x.K1, y.K1, StringComparison.Ordinal);
        public int GetHashCode((string? K0, string? K1) obj) =>
            HashCode.Combine(
                obj.K0 is null ? 0 : StringComparer.Ordinal.GetHashCode(obj.K0),
                obj.K1 is null ? 0 : StringComparer.Ordinal.GetHashCode(obj.K1));
    }

    private sealed class LinkedKeyComparer : IEqualityComparer<(string Workflow, string Field)>
    {
        public bool Equals((string Workflow, string Field) x, (string Workflow, string Field) y) =>
            string.Equals(x.Workflow, y.Workflow, StringComparison.Ordinal) && string.Equals(x.Field, y.Field, StringComparison.Ordinal);
        public int GetHashCode((string Workflow, string Field) obj) =>
            HashCode.Combine(StringComparer.Ordinal.GetHashCode(obj.Workflow), StringComparer.Ordinal.GetHashCode(obj.Field));
    }

    private sealed record RollupAggRow(string Value, string Measure, long N, double Sum, double? Min, double? Max);
    private sealed record RollupSketchRow(string Value, string Measure, string? Sketch);
    private sealed record SubjectDimQueryRow(string Subject, string Value, long N);
}
