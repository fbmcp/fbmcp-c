// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.Core.Search;

/// <summary>
/// <c>Workflow</c> may list several ids separated by commas: any of them. <c>Search</c> keeps the values that
/// contain it, case ignored. <c>Values</c>, when not empty, keeps exactly those values.
/// </summary>
internal sealed record CategoryFilter(string? RunId, string? Workflow, string? Name, DateTimeOffset? From, DateTimeOffset? To,
    string? Search = null, IReadOnlyList<string>? Values = null);

/// <summary>One category value's totals over a range, most matches first.</summary>
internal sealed record CategoryTotal(string Name, string Value, long Matched, int Runs, DateTimeOffset? FirstTs, DateTimeOffset? LastTs);

/// <summary>One page of the category ranking, and how many values there are in all.</summary>
internal sealed record CategoryPage(IReadOnlyList<CategoryTotal> Items, int Total);

/// <summary>One category value's matches on one day, or over the whole range when <see cref="Day"/> is null.</summary>
internal sealed record CategorySeries(DateOnly? Day, string Name, string Value, long Matched, int Runs);

/// <summary>
/// Category counts and totals across runs (docs/features/categories.md). A category keeps every value: nothing is
/// ever folded into an "other" value, here or in fbmcp-w.
/// </summary>
internal sealed class CategoryQueries(FbmcpDbContext db)
{
    public const int MaxSeries = 20;

    /// <summary>
    /// One page of the category values over a range, most matches first. Time is event time: a category row is in the
    /// range when its events (<c>first_ts</c> to <c>last_ts</c>) overlap it; a row without event times uses the time it
    /// was received.
    /// </summary>
    public async Task<CategoryPage> TopAsync(CategoryFilter f, int page, int pageSize, CancellationToken ct)
    {
        DateTimeOffset? from = f.From?.ToUniversalTime(), to = f.To?.ToUniversalTime();
        string? search = string.IsNullOrEmpty(f.Search) ? null : f.Search;
        string[]? values = f.Values is { Count: > 0 } v ? [.. v] : null;
        int offset = (Math.Max(1, page) - 1) * pageSize;
        List<TopRow> rows = await db.Database.SqlQuery<TopRow>($$"""
            SELECT
                c.name AS "Name", c.value AS "Value",
                sum(c.matched)::bigint AS "Matched",
                count(DISTINCT c.run_id)::int AS "Runs",
                min(c.first_ts) AS "FirstTs", max(c.last_ts) AS "LastTs",
                (count(*) OVER ())::int AS "Total"
            FROM run_categories c
            WHERE ({{f.RunId}}::text IS NULL OR c.run_id = {{f.RunId}}::text)
              AND ({{f.Workflow}}::text IS NULL OR c.workflow = ANY(string_to_array({{f.Workflow}}::text, ',')))
              AND ({{f.Name}}::text IS NULL OR c.name = {{f.Name}}::text)
              AND ({{search}}::text IS NULL OR strpos(lower(c.value), lower({{search}}::text)) > 0)
              AND ({{values}}::text[] IS NULL OR c.value = ANY({{values}}::text[]))
              AND ({{from}}::timestamptz IS NULL OR coalesce(c.last_ts, c.received_at) >= {{from}}::timestamptz)
              AND ({{to}}::timestamptz IS NULL OR coalesce(c.first_ts, c.received_at) < {{to}}::timestamptz)
            GROUP BY c.name, c.value
            ORDER BY 3 DESC, c.name, c.value
            LIMIT {{pageSize}} OFFSET {{offset}}
            """).ToListAsync(ct);
        int total = rows.Count > 0 ? rows[0].Total : offset == 0 ? 0 : await CountAsync(f, ct);
        return new CategoryPage([.. rows.Select(r => new CategoryTotal(r.Name, r.Value, r.Matched, r.Runs, r.FirstTs, r.LastTs))], total);
    }

    /// <summary>How many distinct values match the filter (for a page past the end).</summary>
    private async Task<int> CountAsync(CategoryFilter f, CancellationToken ct) =>
        (await TopAsync(f, 1, 1, ct)).Total;

    /// <summary>
    /// Matches per category value per day, or per value only. The values are <see cref="CategoryFilter.Values"/>
    /// when given, else the top <paramref name="maxSeries"/> over the range. Values left out are not added up anywhere.
    /// </summary>
    public async Task<IReadOnlyList<CategorySeries>> TotalsAsync(CategoryFilter f, bool byDay, int maxSeries, CancellationToken ct)
    {
        DateTimeOffset? from = f.From?.ToUniversalTime(), to = f.To?.ToUniversalTime();
        string? search = string.IsNullOrEmpty(f.Search) ? null : f.Search;
        string[]? values = f.Values is { Count: > 0 } v ? [.. v] : null;
        List<SeriesRow> rows = await db.Database.SqlQuery<SeriesRow>($$"""
            WITH ranked AS (
                SELECT c.name, c.value, sum(c.matched) AS total
                FROM run_categories c
                WHERE ({{f.RunId}}::text IS NULL OR c.run_id = {{f.RunId}}::text)
                  AND ({{f.Workflow}}::text IS NULL OR c.workflow = ANY(string_to_array({{f.Workflow}}::text, ',')))
                  AND ({{f.Name}}::text IS NULL OR c.name = {{f.Name}}::text)
                  AND ({{search}}::text IS NULL OR strpos(lower(c.value), lower({{search}}::text)) > 0)
                  AND ({{values}}::text[] IS NULL OR c.value = ANY({{values}}::text[]))
                  AND ({{from}}::timestamptz IS NULL OR coalesce(c.last_ts, c.received_at) >= {{from}}::timestamptz)
                  AND ({{to}}::timestamptz IS NULL OR coalesce(c.first_ts, c.received_at) < {{to}}::timestamptz)
                GROUP BY c.name, c.value
                ORDER BY total DESC, c.name, c.value
                LIMIT {{maxSeries}}
            )
            SELECT
                CASE WHEN {{byDay}} AND c.day <> '' THEN c.day END AS "Day",
                r.name AS "Name",
                r.value AS "Value",
                sum(c.matched)::bigint AS "Matched",
                count(DISTINCT c.run_id)::int AS "Runs"
            FROM run_categories c
            JOIN ranked r ON r.name = c.name AND r.value = c.value
            WHERE ({{f.RunId}}::text IS NULL OR c.run_id = {{f.RunId}}::text)
              AND ({{f.Workflow}}::text IS NULL OR c.workflow = ANY(string_to_array({{f.Workflow}}::text, ',')))
              AND ({{from}}::timestamptz IS NULL OR coalesce(c.last_ts, c.received_at) >= {{from}}::timestamptz)
              AND ({{to}}::timestamptz IS NULL OR coalesce(c.first_ts, c.received_at) < {{to}}::timestamptz)
            GROUP BY 1, 2, 3
            ORDER BY 1 NULLS FIRST, 3, 2
            """).ToListAsync(ct);
        return rows.Select(r => new CategorySeries(ParseDay(r.Day), r.Name, r.Value, r.Matched, r.Runs)).ToList();
    }

    private static DateOnly? ParseDay(string? day) =>
        DateOnly.TryParseExact(day, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out DateOnly d) ? d : null;

    private sealed record TopRow(string Name, string Value, long Matched, int Runs, DateTimeOffset? FirstTs, DateTimeOffset? LastTs, int Total);
    private sealed record SeriesRow(string? Day, string Name, string Value, long Matched, int Runs);
}
