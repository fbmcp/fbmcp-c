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

/// <summary>
/// Keeps the subjects whose value in a column is one of <see cref="Values"/> (text, case ignored) and/or a number from
/// <see cref="Min"/> to <see cref="Max"/> (both included). A subject with no value in the column does not pass.
/// </summary>
internal sealed record JoinCondition(string Column, IReadOnlyList<string>? Values, double? Min, double? Max);

/// <summary>What a join column reads for each subject.</summary>
internal enum JoinKind { Mean, Sum, Min, Max, Count, Dimension }

/// <summary>One column of a join: a workflow and a measure aggregate, the row count, or a dimension value.</summary>
internal sealed record JoinColumn(string Name, string Workflow, JoinKind Kind, string Field);

/// <summary>One subject and its value per column (a number, a text, or null without rows in that column's workflow).</summary>
internal sealed record JoinRow(string Subject, object?[] Values);

/// <summary>How many subjects a workflow has, and how many of the join's subjects it lacks.</summary>
internal sealed record JoinWorkflow(string Workflow, long Subjects, long Missing);

/// <summary>The spread of one numeric column over the subjects of a group.</summary>
internal sealed record JoinStats(long N, double Mean, double Median, double Min, double Max);

/// <summary>A group of subjects that share a dimension value, with the stats of each numeric column. Value is null for the subjects without one.</summary>
internal sealed record JoinGroup(string? Value, long Subjects, IReadOnlyDictionary<string, JoinStats?> Stats);

/// <summary>A cell of two dimensions: the subjects that have <see cref="Value"/> in the first and <see cref="Value2"/> in the second, with the stats of each numeric column. A null value is the subjects without one.</summary>
internal sealed record JoinCell(string? Value, string? Value2, long Subjects, IReadOnlyDictionary<string, JoinStats?> Stats);

/// <summary>How many of a cohort's subjects have each value of the group-by dimension (null: none).</summary>
internal sealed record JoinCohortGroup(string? Value, long Subjects);

/// <summary>
/// The first <c>top</c> subjects by the sort column (highest first, or lowest first when ascending) that have a number
/// there, and how they spread over the values of the group-by dimension, to compare with all subjects.
/// </summary>
internal sealed record JoinCohort(long Subjects, IReadOnlyList<JoinCohortGroup> Groups);

internal sealed record JoinPage(
    string SubjectField, IReadOnlyList<JoinRow> Items, int Total, long Matched, IReadOnlyList<JoinWorkflow> Workflows,
    IReadOnlyList<JoinGroup>? Groups = null, JoinGroup? Overall = null, IReadOnlyList<JoinCell>? Cells = null, JoinCohort? Cohort = null);

/// <summary>A request the join cannot answer; <see cref="Errors"/> are field problems for a 400.</summary>
internal sealed class JoinRefused(Dictionary<string, string[]> errors) : Exception("The join was refused")
{
    public Dictionary<string, string[]> Errors { get; } = errors;
}

/// <summary>
/// Puts workflows side by side by <c>dataset.subject.field</c>: one row per subject, one value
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
        "mean" => JoinKind.Mean,
        "sum" => JoinKind.Sum,
        "min" => JoinKind.Min,
        "max" => JoinKind.Max,
        "count" => JoinKind.Count,
        "dimension" => JoinKind.Dimension,
        _ => null,
    };

    public async Task<JoinPage> JoinAsync(
        IReadOnlyList<JoinColumn> columns, DateOnly? from, DateOnly? to, int sortColumn, bool desc, int page, int pageSize, CancellationToken ct,
        int groupColumn = -1, string? subjectContains = null, int groupColumn2 = -1, int top = 0, IReadOnlyList<JoinCondition>? where = null)
    {
        string[] workflows = [.. columns.Select(c => c.Workflow).Distinct(StringComparer.Ordinal)];
        Dictionary<string, JsonObject?> datasetOf = await datasets.OfAsync(workflows, ct);
        Dictionary<string, HashSet<string>> personal = await datasets.PersonalAsync(workflows, ct);
        string field = Check(columns, workflows, datasetOf, personal);

        // Workflows whose texts write decimals with a comma: a dimension value is read their way.
        var commaWorkflows = new HashSet<string>(StringComparer.Ordinal);
        foreach (string w in workflows)
        {
            if (await Configs.NumberFormat.DecimalCommaAsync(db, w, ct)) commaWorkflows.Add(w);
        }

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
        if (where is { Count: > 0 })
        {
            // The cohort: every later number (subjects, groups, matched, missing) covers only the subjects that pass.
            all = Keep(columns, perColumn, all, where, commaWorkflows);
            foreach (HashSet<string> s in inWorkflow.Values) s.IntersectWith(all);
        }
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
        List<JoinGroup>? groups = null;
        JoinGroup? overall = null;
        List<JoinCell>? cells = null;
        if (groupColumn >= 0)
        {
            // Over every subject, before any subject filter: the group a subject is in is what it is compared with.
            (groups, overall, cells) = Groups(columns, perColumn, all, groupColumn, groupColumn2);
        }
        JoinCohort? cohort = top > 0 && sortColumn >= 0 && groupColumn >= 0 ? Cohort(perColumn, all, sortColumn, desc, groupColumn, top) : null;
        if (subjectContains is { Length: > 0 })
        {
            ordered = ordered.Where(x => x.Contains(subjectContains, StringComparison.OrdinalIgnoreCase));
        }
        string[] listed = [.. ordered];
        string[] pageSubjects = [.. listed.Skip((Math.Max(1, page) - 1) * pageSize).Take(pageSize)];
        JoinRow[] items = [.. pageSubjects.Select(s => new JoinRow(s, [.. perColumn.Select(c => c.GetValueOrDefault(s) is { } v && v != NoValue ? v : null)]))];
        return new JoinPage(field, items, listed.Length, matched,
            [.. workflows.Select(w => new JoinWorkflow(w, inWorkflow[w].Count, all.Count - inWorkflow[w].Count))], groups, overall, cells, cohort);
    }

    /// <summary>The subjects that pass every condition (they all must). Conditions name columns of the join.</summary>
    internal static HashSet<string> Keep(IReadOnlyList<JoinColumn> columns, Dictionary<string, object>[] perColumn, HashSet<string> all, IReadOnlyList<JoinCondition> where,
        IReadOnlySet<string>? commaWorkflows = null)
    {
        var kept = new HashSet<string>(all, StringComparer.Ordinal);
        foreach (JoinCondition c in where)
        {
            int i = columns.ToList().FindIndex(x => x.Name == c.Column);
            Dictionary<string, object> values = perColumn[i];
            bool comma = commaWorkflows?.Contains(columns[i].Workflow) == true;
            HashSet<string>? texts = c.Values is { Count: > 0 } ? new(c.Values, StringComparer.OrdinalIgnoreCase) : null;
            kept.RemoveWhere(s =>
            {
                if (!values.TryGetValue(s, out object? v) || v == NoValue) return true;
                double? number = v is double d ? d
                    : Segments.SegmentFormat.TryNumber(System.Text.Encoding.UTF8.GetBytes((string)v), comma, out double parsed) ? parsed : null;
                string text = v is double n ? n.ToString(System.Globalization.CultureInfo.InvariantCulture) : (string)v;
                if (texts is not null && !texts.Contains(text)) return true;
                if (c.Min is { } lo && (number is null || number < lo)) return true;
                return c.Max is { } hi && (number is null || number > hi);
            });
        }
        return kept;
    }

    /// <summary>The first <paramref name="top"/> subjects with a number in the sort column, grouped by the dimension column.</summary>
    internal static JoinCohort Cohort(Dictionary<string, object>[] perColumn, HashSet<string> all, int sortColumn, bool desc, int groupColumn, int top)
    {
        Dictionary<string, object> by = perColumn[groupColumn];
        string[] members = [.. Sorted(all, perColumn[sortColumn], desc).Where(s => perColumn[sortColumn].GetValueOrDefault(s) is double).Take(top)];
        List<JoinCohortGroup> groups = [.. members.GroupBy(s => by.GetValueOrDefault(s) as string, StringComparer.Ordinal)
            .OrderBy(g => g.Key is null ? 1 : 0).ThenBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new JoinCohortGroup(g.Key, g.Count()))];
        return new JoinCohort(members.Length, groups);
    }

    /// <summary>
    /// Per value of the dimension column <paramref name="groupColumn"/>: how many subjects, and mean, median, min and max
    /// of each numeric column over those subjects. The overall group is every subject. A subject with no number for a
    /// column adds nothing to that column.
    /// </summary>
    internal static (List<JoinGroup> Groups, JoinGroup Overall, List<JoinCell>? Cells) Groups(
        IReadOnlyList<JoinColumn> columns, Dictionary<string, object>[] perColumn, HashSet<string> all, int groupColumn, int groupColumn2)
    {
        (long Subjects, Dictionary<string, JoinStats?> Stats) Measure(IEnumerable<string> subjects)
        {
            string[] members = [.. subjects];
            var stats = new Dictionary<string, JoinStats?>();
            for (int i = 0; i < columns.Count; i++)
            {
                if (columns[i].Kind == JoinKind.Dimension) continue;
                double[] v = [.. members.Select(m => perColumn[i].GetValueOrDefault(m)).OfType<double>().Order()];
                stats[columns[i].Name] = v.Length == 0 ? null
                    : new JoinStats(v.Length, v.Average(), v.Length % 2 == 1 ? v[v.Length / 2] : (v[v.Length / 2 - 1] + v[v.Length / 2]) / 2, v[0], v[^1]);
            }
            return (members.Length, stats);
        }

        JoinGroup Of(string? value, IEnumerable<string> subjects)
        {
            (long n, Dictionary<string, JoinStats?> stats) = Measure(subjects);
            return new JoinGroup(value, n, stats);
        }

        Dictionary<string, object> by = perColumn[groupColumn];
        string? GroupOf(string subject) => by.GetValueOrDefault(subject) as string;
        List<JoinGroup> groups = [.. all.GroupBy(GroupOf, StringComparer.Ordinal)
            .OrderBy(g => g.Key is null ? 1 : 0).ThenBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => Of(g.Key, g))];
        List<JoinCell>? cells = null;
        if (groupColumn2 >= 0)
        {
            Dictionary<string, object> by2 = perColumn[groupColumn2];
            string? Group2Of(string subject) => by2.GetValueOrDefault(subject) as string;
            cells = [.. all.GroupBy(s => (GroupOf(s), Group2Of(s)))
                .OrderBy(g => g.Key.Item1 is null ? 1 : 0).ThenBy(g => g.Key.Item1, StringComparer.Ordinal)
                .ThenBy(g => g.Key.Item2 is null ? 1 : 0).ThenBy(g => g.Key.Item2, StringComparer.Ordinal)
                .Select(g =>
                {
                    (long n, Dictionary<string, JoinStats?> stats) = Measure(g);
                    return new JoinCell(g.Key.Item1, g.Key.Item2, n, stats);
                })];
        }
        return (groups, Of(null, all), cells);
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
    /// The value a subject has most often for a dimension (the smallest when tied).
    /// Reads materialized <c>run_subject_dims</c> in O(1) when untimed; falls back to projected FC2\0 scan otherwise.
    /// </summary>
    private async Task<Dictionary<string, object>> DimensionAsync(JoinColumn c, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        if (from is null && to is null)
        {
            List<SubjectDimRow> mat = await db.Database.SqlQuery<SubjectDimRow>($"""
                SELECT subject AS "Subject", value AS "Value", sum(n)::bigint AS "N"
                FROM run_subject_dims
                WHERE workflow = {c.Workflow} AND dimension = {c.Field}
                GROUP BY subject, value
                """).ToListAsync(ct);
            if (mat.Count > 0)
            {
                var grouped = new Dictionary<string, (string Val, long Count)>(StringComparer.Ordinal);
                foreach (SubjectDimRow row in mat)
                {
                    if (!grouped.TryGetValue(row.Subject, out var best)
                        || row.N > best.Count
                        || (row.N == best.Count && string.CompareOrdinal(row.Value, best.Val) < 0))
                    {
                        if (!grouped.ContainsKey(row.Subject) && grouped.Count >= MaxSubjects) throw TooMany(c);
                        grouped[row.Subject] = (row.Value, row.N);
                    }
                }
                return grouped.ToDictionary(kv => kv.Key, kv => (object)kv.Value.Val, StringComparer.Ordinal);
            }
            bool hasMatForWorkflow = await db.RunSubjectDims.AsNoTracking().AnyAsync(r => r.Workflow == c.Workflow, ct);
            if (hasMatForWorkflow) return new Dictionary<string, object>(StringComparer.Ordinal);
        }

        string subjectField = (await datasets.OfAsync([c.Workflow], ct))[c.Workflow]!["subject"]!["field"]!.GetValue<string>();
        bool timed = from is not null || to is not null;
        CompiledFilter cf = await segments.CompileAsync(new RowFilter
        {
            Workflow = c.Workflow,
            From = from is { } d1 ? new DateTimeOffset(d1.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero) : null,
            To = to is { } d2 ? new DateTimeOffset(d2.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero) : null,
        }, ct);
        var counts = new Dictionary<string, Dictionary<string, long>>(StringComparer.Ordinal);
        bool tooMany = false;
        await segments.ScanProjectedAsync(
            cf,
            extra: null,
            needsDecode: s => Array.IndexOf(s.Attrs, subjectField) >= 0,
            needAttrs: s =>
            {
                int si = Array.IndexOf(s.Attrs, subjectField), di = Array.IndexOf(s.Attrs, c.Field);
                if (si < 0) return [];
                return di >= 0 ? [si, di] : [si];
            },
            needTime: timed,
            needMeta: false,
            needRaw: false,
            decodeTextForNumeric: true,
            body: (_, d) =>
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
            },
            ct: ct);
        if (tooMany) throw TooMany(c);
        return counts.ToDictionary(kv => kv.Key,
            kv => kv.Value.Count == 0 ? NoValue : (object)kv.Value.OrderByDescending(v => v.Value).ThenBy(v => v.Key, StringComparer.Ordinal).First().Key,
            StringComparer.Ordinal);
    }

    private sealed record SubjectDimRow(string Subject, string Value, long N);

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
