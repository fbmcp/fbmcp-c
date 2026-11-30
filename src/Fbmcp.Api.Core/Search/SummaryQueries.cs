// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.Core.Search;

internal sealed record SummaryFilter(string? RunId, string? Workflow, string? Terminal, string? ConfigHash, DateTimeOffset? From, DateTimeOffset? To);

internal sealed record SummaryTotal(string? Terminal, DateOnly? Day, long Matched, int Runs, DateTimeOffset? FirstTs, DateTimeOffset? LastTs);

/// <summary>Summary rows, and totals across runs (docs/plan.md 6).</summary>
internal sealed class SummaryQueries(FbmcpDbContext db)
{
    public IQueryable<RunSummary> Apply(SummaryFilter f)
    {
        ArgumentNullException.ThrowIfNull(f);
        IQueryable<RunSummary> q = db.RunSummaries.AsNoTracking();
        if (f.RunId is not null) q = q.Where(s => s.RunId == f.RunId);
        if (f.Workflow is not null) q = q.Where(s => s.Workflow == f.Workflow);
        if (f.Terminal is not null) q = q.Where(s => s.Terminal == f.Terminal);
        if (f.ConfigHash is not null) q = q.Where(s => s.ConfigHash == f.ConfigHash);
        if (f.From is not null) q = q.Where(s => s.ReceivedAt >= f.From);
        if (f.To is not null) q = q.Where(s => s.ReceivedAt < f.To);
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

    /// <summary>Matches per terminal, per day (of the received time, UTC), or both.</summary>
    public async Task<IReadOnlyList<SummaryTotal>> TotalsAsync(SummaryFilter f, bool byTerminal, bool byDay, CancellationToken ct)
    {
        var rows = await Apply(f)
            .Select(s => new { s.Terminal, s.ReceivedAt, s.Matched, s.RunId, s.FirstTs, s.LastTs })
            .ToListAsync(ct);
        return rows
            .GroupBy(s => (Terminal: byTerminal ? s.Terminal : null, Day: byDay ? DateOnly.FromDateTime(s.ReceivedAt.UtcDateTime) : (DateOnly?)null))
            .Select(g => new SummaryTotal(g.Key.Terminal, g.Key.Day, g.Sum(x => x.Matched), g.Select(x => x.RunId).Distinct().Count(),
                g.Min(x => x.FirstTs), g.Max(x => x.LastTs)))
            .OrderBy(t => t.Day).ThenBy(t => t.Terminal, StringComparer.Ordinal)
            .ToList();
    }
}
