// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.Core.Search;

/// <summary>The summary filters. <paramref name="Workflow"/> is one workflow id, or several separated by commas (any of them).</summary>
internal sealed record SummaryFilter(string? RunId, string? Workflow, string? Terminal, string? ConfigHash, DateTimeOffset? From, DateTimeOffset? To)
{
    /// <summary>The ids of <see cref="Workflow"/>, trimmed; null for no workflow filter.</summary>
    public string[]? WorkflowIds => Workflow?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary><see cref="WorkflowIds"/> joined again without spaces, for SQL's string_to_array; null for no filter.</summary>
    public string? WorkflowList => WorkflowIds is { } ids ? string.Join(',', ids) : null;
}

internal sealed record SummaryTotal(string? Workflow, string? Terminal, DateOnly? Day, long Matched, int Runs, DateTimeOffset? FirstTs, DateTimeOffset? LastTs);

/// <summary>Summary rows, and totals across runs (docs/features/summaries.md).</summary>
internal sealed class SummaryQueries(FbmcpDbContext db)
{
    /// <summary>
    /// The filters. <c>From</c> and <c>To</c> are event time: a summary is in the range when its events
    /// (<c>first_ts</c> to <c>last_ts</c>) overlap it. A summary without event times ("nothing found")
    /// uses the time it was received instead, so it is still listed for the range it was checked in.
    /// </summary>
    public IQueryable<RunSummary> Apply(SummaryFilter f)
    {
        ArgumentNullException.ThrowIfNull(f);
        IQueryable<RunSummary> q = db.RunSummaries.AsNoTracking();
        if (f.RunId is not null) q = q.Where(s => s.RunId == f.RunId);
        if (f.WorkflowIds is { } workflows) q = q.Where(s => workflows.Contains(s.Workflow));
        if (f.Terminal is not null) q = q.Where(s => s.Terminal == f.Terminal);
        if (f.ConfigHash is not null) q = q.Where(s => s.ConfigHash == f.ConfigHash);
        if (f.From?.ToUniversalTime() is { } from) q = q.Where(s => (s.LastTs ?? s.ReceivedAt) >= from);
        if (f.To?.ToUniversalTime() is { } to) q = q.Where(s => (s.FirstTs ?? s.ReceivedAt) < to);
        return q;
    }

    public async Task<(IReadOnlyList<RunSummary> Items, int Total)> ListAsync(SummaryFilter f, int page, int pageSize, CancellationToken ct)
    {
        IQueryable<RunSummary> q = Apply(f);
        int total = await q.CountAsync(ct);
        List<RunSummary> items = await q.OrderByDescending(s => s.ReceivedAt).ThenBy(s => s.Terminal)
            .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return (items, total);
    }

    /// <summary>
    /// Matches per workflow, terminal, day, or any mix. The day is the day the events happened: the summary's own
    /// <c>day</c> group column (fbmcp-w's default groupBy has it). Summaries without one, or with an empty one
    /// (a terminal with nothing found), have no day. Grouped in the database, so only the totals are read.
    /// </summary>
    public async Task<IReadOnlyList<SummaryTotal>> TotalsAsync(SummaryFilter f, bool byTerminal, bool byDay, CancellationToken ct, bool byWorkflow = false)
    {
        ArgumentNullException.ThrowIfNull(f);
        DateTimeOffset? from = f.From?.ToUniversalTime(), to = f.To?.ToUniversalTime();
        // The same filters as Apply. The casts give each parameter a type when its value is null.
        List<TotalRow> rows = await db.Database.SqlQuery<TotalRow>($$"""
            SELECT * FROM (
            SELECT
                CASE WHEN {{byWorkflow}} THEN s.workflow END AS "Workflow",
                CASE WHEN {{byTerminal}} THEN s.terminal END AS "Terminal",
                CASE WHEN {{byDay}} AND s.group_values->>'day' ~ '^[0-9]{4}-[0-9]{2}-[0-9]{2}$'
                     THEN s.group_values->>'day' END AS "Day",
                sum(s.matched)::bigint AS "Matched",
                count(DISTINCT s.run_id)::int AS "Runs",
                min(s.first_ts) AS "FirstTs",
                max(s.last_ts) AS "LastTs"
            FROM run_summaries s
            WHERE ({{f.RunId}}::text IS NULL OR s.run_id = {{f.RunId}}::text)
              AND ({{f.WorkflowList}}::text IS NULL OR s.workflow = ANY(string_to_array({{f.WorkflowList}}::text, ',')))
              AND ({{f.Terminal}}::text IS NULL OR s.terminal = {{f.Terminal}}::text)
              AND ({{f.ConfigHash}}::text IS NULL OR s.config_hash = {{f.ConfigHash}}::text)
              AND ({{from}}::timestamptz IS NULL OR coalesce(s.last_ts, s.received_at) >= {{from}}::timestamptz)
              AND ({{to}}::timestamptz IS NULL OR coalesce(s.first_ts, s.received_at) < {{to}}::timestamptz)
            GROUP BY 1, 2, 3
            ) t
            ORDER BY t."Day" NULLS FIRST, t."Workflow" COLLATE "C" NULLS FIRST, t."Terminal" COLLATE "C" NULLS FIRST
            """).ToListAsync(ct);
        return rows.Select(r => new SummaryTotal(r.Workflow, r.Terminal, ParseDay(r.Day), r.Matched, r.Runs, r.FirstTs, r.LastTs)).ToList();
    }

    private static DateOnly? ParseDay(string? day) =>
        DateOnly.TryParseExact(day, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out DateOnly d) ? d : null;

    private sealed record TotalRow(string? Workflow, string? Terminal, string? Day, long Matched, int Runs, DateTimeOffset? FirstTs, DateTimeOffset? LastTs);
}
