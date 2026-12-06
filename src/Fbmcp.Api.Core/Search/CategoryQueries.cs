// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.Core.Search;

/// <summary><c>Workflow</c> may list several ids separated by commas: any of them.</summary>
internal sealed record CategoryFilter(string? RunId, string? Workflow, string? Name, DateTimeOffset? From, DateTimeOffset? To);

/// <summary>One category value's totals over a range, most matches first.</summary>
internal sealed record CategoryTotal(string Name, string Value, long Matched, int Runs, DateTimeOffset? FirstTs, DateTimeOffset? LastTs);

/// <summary>One category value's matches on one day; <see cref="Value"/> is null for the values past the top series ("other").</summary>
internal sealed record CategorySeries(DateOnly? Day, string? Name, string? Value, long Matched, int Runs);

/// <summary>Category counts and totals across runs (docs/features/categories.md).</summary>
internal sealed class CategoryQueries(FbmcpDbContext db)
{
    public const int MaxTop = 100;
    public const int MaxSeries = 20;

    /// <summary>
    /// The top category values over a range. Time is event time: a category row is in the range when its events
    /// (<c>first_ts</c> to <c>last_ts</c>) overlap it; a row without event times uses the time it was received.
    /// </summary>
    public async Task<IReadOnlyList<CategoryTotal>> TopAsync(CategoryFilter f, int max, CancellationToken ct)
    {
        DateTimeOffset? from = f.From?.ToUniversalTime(), to = f.To?.ToUniversalTime();
        List<TopRow> rows = await db.Database.SqlQuery<TopRow>($$"""
            SELECT
                c.name AS "Name", c.value AS "Value",
                sum(c.matched)::bigint AS "Matched",
                count(DISTINCT c.run_id)::int AS "Runs",
                min(c.first_ts) AS "FirstTs", max(c.last_ts) AS "LastTs"
            FROM run_categories c
            WHERE ({{f.RunId}}::text IS NULL OR c.run_id = {{f.RunId}}::text)
              AND ({{f.Workflow}}::text IS NULL OR c.workflow = ANY(string_to_array({{f.Workflow}}::text, ',')))
              AND ({{f.Name}}::text IS NULL OR c.name = {{f.Name}}::text)
              AND ({{from}}::timestamptz IS NULL OR coalesce(c.last_ts, c.received_at) >= {{from}}::timestamptz)
              AND ({{to}}::timestamptz IS NULL OR coalesce(c.first_ts, c.received_at) < {{to}}::timestamptz)
            GROUP BY c.name, c.value
            ORDER BY 3 DESC, c.value
            LIMIT {{max}}
            """).ToListAsync(ct);
        return rows.Select(r => new CategoryTotal(r.Name, r.Value, r.Matched, r.Runs, r.FirstTs, r.LastTs)).ToList();
    }

    /// <summary>
    /// Matches per category value per day, or per value only. The values are the top <paramref name="maxSeries"/>
    /// over the range; everything else is added up into one "other" row with a null name and value.
    /// </summary>
    public async Task<IReadOnlyList<CategorySeries>> TotalsAsync(CategoryFilter f, bool byDay, int maxSeries, CancellationToken ct)
    {
        DateTimeOffset? from = f.From?.ToUniversalTime(), to = f.To?.ToUniversalTime();
        List<SeriesRow> rows = await db.Database.SqlQuery<SeriesRow>($$"""
            WITH ranked AS (
                SELECT c.name, c.value, sum(c.matched) AS total
                FROM run_categories c
                WHERE ({{f.RunId}}::text IS NULL OR c.run_id = {{f.RunId}}::text)
                  AND ({{f.Workflow}}::text IS NULL OR c.workflow = ANY(string_to_array({{f.Workflow}}::text, ',')))
                  AND ({{f.Name}}::text IS NULL OR c.name = {{f.Name}}::text)
                  AND ({{from}}::timestamptz IS NULL OR coalesce(c.last_ts, c.received_at) >= {{from}}::timestamptz)
                  AND ({{to}}::timestamptz IS NULL OR coalesce(c.first_ts, c.received_at) < {{to}}::timestamptz)
                GROUP BY c.name, c.value
                ORDER BY total DESC, c.value
                LIMIT {{maxSeries}}
            )
            SELECT
                CASE WHEN {{byDay}} AND c.day <> '' THEN c.day END AS "Day",
                r.name AS "Name",
                r.value AS "Value",
                sum(c.matched)::bigint AS "Matched",
                count(DISTINCT c.run_id)::int AS "Runs"
            FROM run_categories c
            LEFT JOIN ranked r ON r.name = c.name AND r.value = c.value
            WHERE ({{f.RunId}}::text IS NULL OR c.run_id = {{f.RunId}}::text)
              AND ({{f.Workflow}}::text IS NULL OR c.workflow = ANY(string_to_array({{f.Workflow}}::text, ',')))
              AND ({{f.Name}}::text IS NULL OR c.name = {{f.Name}}::text)
              AND ({{from}}::timestamptz IS NULL OR coalesce(c.last_ts, c.received_at) >= {{from}}::timestamptz)
              AND ({{to}}::timestamptz IS NULL OR coalesce(c.first_ts, c.received_at) < {{to}}::timestamptz)
            GROUP BY 1, 2, 3
            ORDER BY 1 NULLS FIRST, 3 NULLS LAST, 2
            """).ToListAsync(ct);
        return rows.Select(r => new CategorySeries(ParseDay(r.Day), r.Name, r.Value, r.Matched, r.Runs)).ToList();
    }

    private static DateOnly? ParseDay(string? day) =>
        DateOnly.TryParseExact(day, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out DateOnly d) ? d : null;

    private sealed record TopRow(string Name, string Value, long Matched, int Runs, DateTimeOffset? FirstTs, DateTimeOffset? LastTs);
    private sealed record SeriesRow(string? Day, string? Name, string? Value, long Matched, int Runs);
}
