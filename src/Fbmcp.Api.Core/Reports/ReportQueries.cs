// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.Core.Reports;

/// <summary>
/// One group of summaries. <see cref="Period"/> is the first day of the group's day, week (Monday) or month, null when
/// not grouped by period or for summaries without a day. <see cref="Undated"/> is the matches of summaries without a day.
/// </summary>
internal sealed record ReportGroup(
    string? Workflow, string? Terminal, DateOnly? Period, long Matched, int DaysWithData, int TerminalsChecked,
    int TerminalsMatched, int Runs, long Undated);

/// <summary>
/// The summary totals a report needs that /summaries/totals does not give: distinct days with data, terminals checked
/// and terminals with matches per group, and periods of a week or a month. Same time rule as SummaryQueries: a summary
/// counts when its events overlap the range.
/// </summary>
internal sealed class ReportQueries(FbmcpDbContext db)
{
    /// <param name="workflows">Workflow ids separated by commas.</param>
    /// <param name="period">day, week, month, or null for no period.</param>
    public async Task<IReadOnlyList<ReportGroup>> GroupsAsync(
        string workflows, DateTimeOffset from, DateTimeOffset to, bool byWorkflow, bool byTerminal, string? period, CancellationToken ct)
    {
        if (period is not (null or "day" or "week" or "month")) throw new ArgumentOutOfRangeException(nameof(period));
        from = from.ToUniversalTime();
        to = to.ToUniversalTime();
        List<Row> rows = await db.Database.SqlQuery<Row>($$"""
            SELECT
                CASE WHEN {{byWorkflow}} THEN s.workflow END AS "Workflow",
                CASE WHEN {{byTerminal}} THEN s.terminal END AS "Terminal",
                CASE WHEN {{period}}::text IS NOT NULL AND d.day IS NOT NULL
                     THEN to_char(date_trunc({{period}}::text, d.day::timestamp), 'YYYY-MM-DD') END AS "Period",
                sum(s.matched)::bigint AS "Matched",
                count(DISTINCT d.day)::int AS "DaysWithData",
                count(DISTINCT s.terminal)::int AS "TerminalsChecked",
                count(DISTINCT s.terminal) FILTER (WHERE s.matched > 0)::int AS "TerminalsMatched",
                count(DISTINCT s.run_id)::int AS "Runs",
                coalesce(sum(s.matched) FILTER (WHERE d.day IS NULL), 0)::bigint AS "Undated"
            FROM run_summaries s
            CROSS JOIN LATERAL (
                SELECT CASE WHEN s.group_values->>'day' ~ '^[0-9]{4}-[0-9]{2}-[0-9]{2}$'
                            THEN (s.group_values->>'day')::date END AS day
            ) d
            WHERE s.workflow = ANY(string_to_array({{workflows}}::text, ','))
              AND coalesce(s.last_ts, s.received_at) >= {{from}}::timestamptz
              AND coalesce(s.first_ts, s.received_at) < {{to}}::timestamptz
            GROUP BY 1, 2, 3
            """).ToListAsync(ct);
        return [.. rows.Select(r => new ReportGroup(r.Workflow, r.Terminal, ParseDay(r.Period), r.Matched, r.DaysWithData,
            r.TerminalsChecked, r.TerminalsMatched, r.Runs, r.Undated))];
    }

    private static DateOnly? ParseDay(string? day) =>
        DateOnly.TryParseExact(day, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out DateOnly d) ? d : null;

    private sealed record Row(
        string? Workflow, string? Terminal, string? Period, long Matched, int DaysWithData, int TerminalsChecked,
        int TerminalsMatched, int Runs, long Undated);
}
