// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Fbmcp.Api.Core.Search;

/// <summary>Filters shared by every row search (docs/plan.md 6).</summary>
internal sealed record RowFilter
{
    public string? RunId { get; init; }
    public string? Workflow { get; init; }
    public string? Terminal { get; init; }
    public string? Archive { get; init; }
    public string? File { get; init; }
    public DateTimeOffset? From { get; init; }
    public DateTimeOffset? To { get; init; }

    /// <summary>Text the raw line contains (case-insensitive).</summary>
    public string? Text { get; init; }

    /// <summary>A JSON object the row's attrs must contain, for example {"level":"ERROR"}.</summary>
    public string? Attrs { get; init; }

}

/// <summary>Row search: filters, pages and the export stream (docs/plan.md 6).</summary>
internal sealed class RowSearchService(FbmcpDbContext db)
{
    public static IQueryable<ReportRow> Apply(IQueryable<ReportRow> q, RowFilter f)
    {
        ArgumentNullException.ThrowIfNull(f);
        if (f.RunId is not null) q = q.Where(r => r.RunId == f.RunId);
        if (f.Workflow is not null) q = q.Where(r => r.Workflow == f.Workflow);
        if (f.Terminal is not null) q = q.Where(r => r.Terminal == f.Terminal);
        if (f.Archive is not null) q = q.Where(r => r.Archive == f.Archive);
        if (f.File is not null) q = q.Where(r => r.File == f.File);
        if (f.From is not null) q = q.Where(r => r.Ts >= f.From);
        if (f.To is not null) q = q.Where(r => r.Ts < f.To);
        if (!string.IsNullOrEmpty(f.Text)) q = q.Where(r => EF.Functions.ILike(r.Raw, "%" + EscapeLike(f.Text) + "%", "\\"));
        if (!string.IsNullOrEmpty(f.Attrs)) q = q.Where(r => EF.Functions.JsonContains(r.Attrs, f.Attrs));
        return q;
    }

    public async Task<(IReadOnlyList<ReportRow> Items, int Total)> SearchAsync(RowFilter f, int page, int pageSize, CancellationToken ct)
    {
        IQueryable<ReportRow> q = Apply(db.ReportRows.AsNoTracking(), f);
        int total = await q.CountAsync(ct);
        List<ReportRow> items = await q.OrderByDescending(r => r.Ts).ThenByDescending(r => r.Id)
            .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return (items, total);
    }

    public IAsyncEnumerable<ReportRow> StreamAsync(RowFilter f) =>
        Apply(db.ReportRows.AsNoTracking(), f).OrderBy(r => r.Ts).ThenBy(r => r.Id).AsAsyncEnumerable();

    public Task<ReportRow?> GetAsync(long id, CancellationToken ct) =>
        db.ReportRows.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct);

    internal static string EscapeLike(string s) => s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
}
