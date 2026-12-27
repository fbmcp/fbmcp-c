// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Api.Core.Configs;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.Core.Measures;

/// <summary>
/// One workflow's measure over one dimension. <see cref="Measure"/> "" is the row count; <see cref="Dimension"/> ""
/// is every row. <see cref="From"/> and <see cref="To"/> are UTC days (To exclusive); with either, rows without a time
/// are left out. <see cref="Search"/> keeps values that contain it, case ignored.
/// </summary>
internal sealed record MeasureFilter(string Workflow, string Dimension, string Measure, DateOnly? From, DateOnly? To, string? Search = null);

/// <summary>A measure over the rows of one dimension value. Mean and quantiles are null without numbers.</summary>
internal sealed record MeasureTotal(
    string Value, long N, long Invalid, double Sum, double? Mean, double? Min, double? Max, double? P10, double? P50, double? P90, int Runs);

internal sealed record MeasurePage(IReadOnlyList<MeasureTotal> Items, int Total);

/// <summary>The spread of a measure over the rows of one dimension value.</summary>
internal sealed record MeasureDistribution(
    long N, long Invalid, double Sum, double? Mean, double? Min, double? Max, bool Exact,
    IReadOnlyDictionary<string, double?> Quantiles, IReadOnlyList<(double Value, long Count)> Points);

/// <summary>
/// Reads <c>run_measures</c>. Every value of a dimension is kept, so the list is paged and
/// sorted in Postgres; quantiles are read from the merged sketches of the page's values only.
/// </summary>
internal sealed class MeasureQueries(FbmcpDbContext db, Datasets datasets)
{
    public static readonly string[] Sorts = ["n", "sum", "mean", "min", "max", "value"];

    /// <summary>True when the dimension or the measure is personal in the workflow's dataset now: never served.</summary>
    public async Task<bool> IsPersonalAsync(MeasureFilter f, CancellationToken ct)
    {
        Dictionary<string, HashSet<string>> personal = await datasets.PersonalAsync([f.Workflow], ct);
        return personal.TryGetValue(f.Workflow, out HashSet<string>? p) && (p.Contains(f.Dimension) || p.Contains(f.Measure));
    }

    public async Task<MeasurePage> TopAsync(MeasureFilter f, string sort, bool desc, int page, int pageSize, CancellationToken ct)
    {
        string? from = Day(f.From), to = Day(f.To);
        string? search = string.IsNullOrEmpty(f.Search) ? null : f.Search;
        int offset = (Math.Max(1, page) - 1) * pageSize;
        List<TopRow> rows = await db.Database.SqlQuery<TopRow>($"""
            SELECT
                m.value AS "Value",
                sum(m.n)::bigint AS "N",
                sum(m.invalid)::bigint AS "Invalid",
                sum(m.sum)::float8 AS "Sum",
                min(m.min) AS "Min",
                max(m.max) AS "Max",
                count(DISTINCT m.run_id)::int AS "Runs",
                (count(*) OVER ())::int AS "Total"
            FROM run_measures m
            WHERE m.workflow = {f.Workflow} AND m.dimension = {f.Dimension} AND m.measure = {f.Measure}
              AND ({from}::text IS NULL OR (m.day <> '' AND m.day >= {from}::text))
              AND ({to}::text IS NULL OR (m.day <> '' AND m.day < {to}::text))
              AND ({search}::text IS NULL OR strpos(lower(m.value), lower({search}::text)) > 0)
            GROUP BY m.value
            ORDER BY
                (CASE {sort}
                    WHEN 'n' THEN sum(m.n)::float8
                    WHEN 'sum' THEN sum(m.sum)
                    WHEN 'mean' THEN sum(m.sum) / nullif(sum(m.n), 0)
                    WHEN 'min' THEN min(m.min)
                    WHEN 'max' THEN max(m.max)
                 END) * (CASE WHEN {desc} THEN -1 ELSE 1 END) NULLS LAST,
                CASE WHEN {sort} = 'value' AND {desc} THEN m.value END DESC,
                m.value
            LIMIT {pageSize} OFFSET {offset}
            """).ToListAsync(ct);
        int total = rows.Count > 0 ? rows[0].Total : offset == 0 ? 0 : (await TopAsync(f, sort, desc, 1, 1, ct)).Total;
        Dictionary<string, MeasureSketch> sketches = await SketchesAsync(f, [.. rows.Select(r => r.Value)], ct);
        return new MeasurePage([.. rows.Select(r =>
        {
            MeasureSketch? s = sketches.GetValueOrDefault(r.Value);
            return new MeasureTotal(r.Value, r.N, r.Invalid, r.Sum, r.N > 0 && f.Measure.Length > 0 ? r.Sum / r.N : null,
                r.Min, r.Max, s?.Quantile(0.1), s?.Quantile(0.5), s?.Quantile(0.9), r.Runs);
        })], total);
    }

    /// <summary>The merged spread of one value; null when the value has no rows.</summary>
    public async Task<MeasureDistribution?> DistributionAsync(MeasureFilter f, string value, CancellationToken ct)
    {
        MeasurePage page = await ValueAsync(f, value, ct);
        if (page.Items is not [{ } t]) return null;
        MeasureSketch s = (await SketchesAsync(f, [value], ct)).GetValueOrDefault(value) ?? new MeasureSketch();
        var quantiles = new Dictionary<string, double?>
        {
            ["p10"] = s.Quantile(0.1),
            ["p25"] = s.Quantile(0.25),
            ["p50"] = s.Quantile(0.5),
            ["p75"] = s.Quantile(0.75),
            ["p90"] = s.Quantile(0.9),
        };
        return new MeasureDistribution(t.N, t.Invalid, t.Sum, t.Mean, t.Min, t.Max, s.IsExact, quantiles, [.. s.Points()]);
    }

    private async Task<MeasurePage> ValueAsync(MeasureFilter f, string value, CancellationToken ct)
    {
        string? from = Day(f.From), to = Day(f.To);
        List<TopRow> rows = await db.Database.SqlQuery<TopRow>($"""
            SELECT m.value AS "Value", sum(m.n)::bigint AS "N", sum(m.invalid)::bigint AS "Invalid", sum(m.sum)::float8 AS "Sum",
                   min(m.min) AS "Min", max(m.max) AS "Max", count(DISTINCT m.run_id)::int AS "Runs", 1 AS "Total"
            FROM run_measures m
            WHERE m.workflow = {f.Workflow} AND m.dimension = {f.Dimension} AND m.measure = {f.Measure} AND m.value = {value}
              AND ({from}::text IS NULL OR (m.day <> '' AND m.day >= {from}::text))
              AND ({to}::text IS NULL OR (m.day <> '' AND m.day < {to}::text))
            GROUP BY m.value
            """).ToListAsync(ct);
        return new MeasurePage([.. rows.Select(r => new MeasureTotal(r.Value, r.N, r.Invalid, r.Sum,
            r.N > 0 && f.Measure.Length > 0 ? r.Sum / r.N : null, r.Min, r.Max, null, null, null, r.Runs))], rows.Count);
    }

    private async Task<Dictionary<string, MeasureSketch>> SketchesAsync(MeasureFilter f, string[] values, CancellationToken ct)
    {
        var merged = new Dictionary<string, MeasureSketch>(StringComparer.Ordinal);
        if (values.Length == 0 || f.Measure.Length == 0) return merged;
        string? from = Day(f.From), to = Day(f.To);
        List<SketchRow> rows = await db.Database.SqlQuery<SketchRow>($"""
            SELECT m.value AS "Value", m.sketch::text AS "Sketch"
            FROM run_measures m
            WHERE m.workflow = {f.Workflow} AND m.dimension = {f.Dimension} AND m.measure = {f.Measure}
              AND m.value = ANY({values}) AND m.sketch IS NOT NULL
              AND ({from}::text IS NULL OR (m.day <> '' AND m.day >= {from}::text))
              AND ({to}::text IS NULL OR (m.day <> '' AND m.day < {to}::text))
            """).ToListAsync(ct);
        foreach (SketchRow r in rows)
        {
            if (MeasureSketch.Parse(r.Sketch) is not { } s) continue;
            if (merged.TryGetValue(r.Value, out MeasureSketch? into)) into.Merge(s);
            else merged[r.Value] = s;
        }
        return merged;
    }

    private static string? Day(DateOnly? d) => d?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    private sealed record TopRow(string Value, long N, long Invalid, double Sum, double? Min, double? Max, int Runs, int Total);
    private sealed record SketchRow(string Value, string? Sketch);
}
