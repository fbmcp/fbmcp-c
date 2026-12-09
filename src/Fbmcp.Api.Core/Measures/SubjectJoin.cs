// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json.Nodes;
using Fbmcp.Api.Core.Configs;
using Fbmcp.Api.Core.Search;
using Fbmcp.Api.Core.Segments;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.Core.Measures;

/// <summary>What a join column reads for each subject.</summary>
internal enum JoinKind { Mean, Sum, Min, Max, Count, Dimension }

/// <summary>One column of a join: a workflow and a measure aggregate, the row count, or a dimension value.</summary>
internal sealed record JoinColumn(string Name, string Workflow, JoinKind Kind, string Field);

/// <summary>One subject and its value per column (a number, a text, or null without rows in that column's workflow).</summary>
internal sealed record JoinRow(string Subject, object?[] Values);

/// <summary>How many subjects a workflow has, and how many of the join's subjects it lacks.</summary>
internal sealed record JoinWorkflow(string Workflow, long Subjects, long Missing);

internal sealed record JoinPage(
    string SubjectField, IReadOnlyList<JoinRow> Items, int Total, long Matched, IReadOnlyList<JoinWorkflow> Workflows);

/// <summary>A request the join cannot answer; <see cref="Errors"/> are field problems for a 400.</summary>
internal sealed class JoinRefused(Dictionary<string, string[]> errors) : Exception("The join was refused")
{
    public Dictionary<string, string[]> Errors { get; } = errors;
}

/// <summary>
/// Puts workflows side by side by <c>dataset.subject.field</c> (docs/features/measures.md): one row per subject, one value
/// per column. Measure aggregates and counts read <c>run_measures</c> (the subject field is a measure dimension);
/// a dimension value is read from the workflow's rows, because measures group one dimension at a time and so cannot
/// tell which student is female. Personal fields are refused, like the measures API.
/// </summary>
internal sealed class SubjectJoin(FbmcpDbContext db, Datasets datasets, SegmentQuery segments)
{
    /// <summary>Most columns in one join.</summary>
    public const int MaxColumns = 8;

    /// <summary>Most subjects one column may have; more asks for a narrower day range. Joins are held in memory.</summary>
    public const int MaxSubjects = 200_000;

    public static readonly string[] Kinds = ["mean", "sum", "min", "max", "count", "dimension"];

    public static JoinKind? KindOf(string? s) => s switch
    {
        "mean" => JoinKind.Mean, "sum" => JoinKind.Sum, "min" => JoinKind.Min, "max" => JoinKind.Max,
        "count" => JoinKind.Count, "dimension" => JoinKind.Dimension, _ => null,
    };

    public async Task<JoinPage> JoinAsync(
        IReadOnlyList<JoinColumn> columns, DateOnly? from, DateOnly? to, int sortColumn, bool desc, int page, int pageSize, CancellationToken ct)
    {
        string[] workflows = [.. columns.Select(c => c.Workflow).Distinct(StringComparer.Ordinal)];
        Dictionary<string, JsonObject?> datasetOf = await datasets.OfAsync(workflows, ct);
        Dictionary<string, HashSet<string>> personal = await datasets.PersonalAsync(workflows, ct);
        string field = Check(columns, workflows, datasetOf, personal);

        var perColumn = new Dictionary<string, object>[columns.Count];
        for (int i = 0; i < columns.Count; i++)
        {
            perColumn[i] = columns[i].Kind == JoinKind.Dimension
                ? await DimensionAsync(columns[i], from, to, ct)
                : await AggregateAsync(columns[i], field, from, to, ct);
        }

        // Subjects per workflow, over all of the workflow's columns, so "missing" does not depend on which column is looked at.
        var inWorkflow = workflows.ToDictionary(w => w, _ => new HashSet<string>(StringComparer.Ordinal), StringComparer.Ordinal);
        for (int i = 0; i < columns.Count; i++) inWorkflow[columns[i].Workflow].UnionWith(perColumn[i].Keys);
        var all = new HashSet<string>(StringComparer.Ordinal);
        foreach (HashSet<string> s in inWorkflow.Values) all.UnionWith(s);
        long matched = all.Count(subject => inWorkflow.Values.All(s => s.Contains(subject)));

        IEnumerable<string> ordered = all.Order(StringComparer.Ordinal);
        if (sortColumn >= 0)
        {
            Dictionary<string, object> values = perColumn[sortColumn];
            ordered = Sorted(all, values, desc);
        }
        else if (desc)
        {
            ordered = ordered.Reverse();
        }
        string[] pageSubjects = [.. ordered.Skip((Math.Max(1, page) - 1) * pageSize).Take(pageSize)];
        JoinRow[] items = [.. pageSubjects.Select(s => new JoinRow(s, [.. perColumn.Select(c => c.GetValueOrDefault(s) is { } v && v != NoValue ? v : null)]))];
        return new JoinPage(field, items, all.Count, matched,
            [.. workflows.Select(w => new JoinWorkflow(w, inWorkflow[w].Count, all.Count - inWorkflow[w].Count))]);
    }

    /// <summary>Subjects by one column's value (numbers numerically, texts by ordinal), missing values last, then by subject.</summary>
    private static IEnumerable<string> Sorted(HashSet<string> subjects, Dictionary<string, object> values, bool desc)
    {
        IEnumerable<string> have = subjects.Where(s => values.TryGetValue(s, out object? v) && v != NoValue).ToList();
        IOrderedEnumerable<string> ordered = (have.Any(s => values[s] is double)
            ? (desc ? have.OrderByDescending(s => values[s] as double? ?? double.MinValue) : have.OrderBy(s => values[s] as double? ?? double.MaxValue))
            : desc ? have.OrderByDescending(s => values[s] as string, StringComparer.Ordinal) : have.OrderBy(s => values[s] as string, StringComparer.Ordinal))
            .ThenBy(s => s, StringComparer.Ordinal);
        return ordered.Concat(subjects.Where(s => !values.TryGetValue(s, out object? v) || v == NoValue).Order(StringComparer.Ordinal));
    }

    /// <summary>Checks the columns against the datasets; returns the subject field they share.</summary>
    private static string Check(IReadOnlyList<JoinColumn> columns, string[] workflows,
        Dictionary<string, JsonObject?> datasetOf, Dictionary<string, HashSet<string>> personal)
    {
        var errors = new Dictionary<string, string[]>();
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string w in workflows)
        {
            if (!datasetOf.TryGetValue(w, out JsonObject? d))
            {
                errors["columns"] = [$"unknown workflow {w}"];
                continue;
            }
            string? subject = d?["subject"]?["field"] is JsonValue v && v.TryGetValue(out string? s) ? s : null;
            if (string.IsNullOrEmpty(subject)) errors["columns"] = [$"{w} has no dataset.subject.field"];
            else fields[w] = subject;
        }
        if (errors.Count > 0) throw new JoinRefused(errors);
        string[] distinct = [.. fields.Values.Distinct(StringComparer.Ordinal)];
        if (distinct.Length != 1)
        {
            throw new JoinRefused(new() { ["columns"] = [$"workflows must share one subject field, got {string.Join(", ", fields.Select(f => $"{f.Key}={f.Value}"))}"] });
        }
        foreach (JoinColumn c in columns)
        {
            HashSet<string> p = personal.GetValueOrDefault(c.Workflow) ?? [];
            if (p.Contains(c.Field) || p.Contains(distinct[0]))
            {
                errors["columns"] = [$"{c.Name}: personal fields are never counted"];
            }
        }
        return errors.Count > 0 ? throw new JoinRefused(errors) : distinct[0];
    }

    /// <summary>Mean, sum, min, max or the row count per subject, from <c>run_measures</c>.</summary>
    private async Task<Dictionary<string, object>> AggregateAsync(JoinColumn c, string subjectField, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        string measure = c.Kind == JoinKind.Count ? "" : c.Field;
        string? f = from?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        string? t = to?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        List<AggRow> rows = await db.Database.SqlQuery<AggRow>($"""
            SELECT m.value AS "Subject", sum(m.n)::bigint AS "N", sum(m.sum)::float8 AS "Sum", min(m.min) AS "Min", max(m.max) AS "Max"
            FROM run_measures m
            WHERE m.workflow = {c.Workflow} AND m.dimension = {subjectField} AND m.measure = {measure}
              AND ({f}::text IS NULL OR (m.day <> '' AND m.day >= {f}::text))
              AND ({t}::text IS NULL OR (m.day <> '' AND m.day < {t}::text))
            GROUP BY m.value
            LIMIT {MaxSubjects + 1}
            """).ToListAsync(ct);
        if (rows.Count > MaxSubjects) throw TooMany(c);
        var result = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (AggRow r in rows)
        {
            // A subject whose rows have no number for the measure is in the workflow, with no value.
            object? v = c.Kind switch
            {
                JoinKind.Count => (double)r.N,
                JoinKind.Mean => r.N > 0 ? r.Sum / r.N : null,
                JoinKind.Sum => r.N > 0 ? r.Sum : null,
                JoinKind.Min => r.Min,
                _ => r.Max,
            };
            result[r.Subject] = v ?? NoValue;
        }
        return result;
    }

    /// <summary>
    /// The value a subject has most often for a dimension (the smallest when tied), read from the workflow's rows.
    /// Rows without the subject or the dimension add nothing; with a day range, rows without a time are left out.
    /// </summary>
    private async Task<Dictionary<string, object>> DimensionAsync(JoinColumn c, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        string subjectField = (await datasets.OfAsync([c.Workflow], ct))[c.Workflow]!["subject"]!["field"]!.GetValue<string>();
        CompiledFilter cf = await segments.CompileAsync(new RowFilter
        {
            Workflow = c.Workflow,
            From = from is { } d1 ? new DateTimeOffset(d1.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero) : null,
            To = to is { } d2 ? new DateTimeOffset(d2.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero) : null,
        }, ct);
        var counts = new Dictionary<string, Dictionary<string, long>>(StringComparer.Ordinal);
        bool tooMany = false;
        await segments.ScanAsync(cf, null, _ => true, (_, d) =>
        {
            if (d is null) return true;
            int sa = d.AttrIndex(subjectField), da = d.AttrIndex(c.Field);
            if (sa < 0) return true;
            for (int i = 0; i < d.Count; i++)
            {
                if (!cf.InTime(d, i) || Text(d, sa, i) is not { Length: > 0 } subject) continue;
                string? value = da < 0 ? null : Text(d, da, i);
                lock (counts)
                {
                    if (counts.Count >= MaxSubjects && !counts.ContainsKey(subject)) { tooMany = true; return false; }
                    if (!counts.TryGetValue(subject, out Dictionary<string, long>? byValue)) counts[subject] = byValue = new(StringComparer.Ordinal);
                    if (value is { Length: > 0 }) byValue[value] = byValue.GetValueOrDefault(value) + 1;
                }
            }
            return true;
        }, ct);
        if (tooMany) throw TooMany(c);
        return counts.ToDictionary(kv => kv.Key,
            kv => kv.Value.Count == 0 ? NoValue : (object)kv.Value.OrderByDescending(v => v.Value).ThenBy(v => v.Key, StringComparer.Ordinal).First().Key,
            StringComparer.Ordinal);
    }

    private static string? Text(SegmentData d, int attr, int row) => d.AttrTag(attr, row) switch
    {
        SegmentFormat.TagNull => null,
        _ => Encoding.UTF8.GetString(d.AttrBytes(attr, row)),
    };

    private static JoinRefused TooMany(JoinColumn c) =>
        new(new() { ["columns"] = [$"{c.Name}: more than {MaxSubjects} subjects; narrow the day range"] });

    /// <summary>A subject that is in the workflow but has no value for the column; shown as null.</summary>
    internal static readonly object NoValue = new();

    private sealed record AggRow(string Subject, long N, double Sum, double? Min, double? Max);
}
