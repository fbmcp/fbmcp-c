// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using Fbmcp.Api.Core.Embeddings;
using Fbmcp.Api.Core.Hashing;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Pgvector;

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

    /// <summary>Text the raw line contains (case-insensitive; the trigram index serves it).</summary>
    public string? Text { get; init; }

    /// <summary>A JSON object the row's attrs must contain, for example {"level":"ERROR"}.</summary>
    public string? Attrs { get; init; }

    /// <summary>A JSON object the row's fields must contain.</summary>
    public string? Fields { get; init; }

    public bool? HashFailed { get; init; }
    public byte[]? RowHash { get; init; }
}

internal sealed record RowHit(ReportRow Row, double? Distance);

internal enum SimilarOutcome
{
    Found,
    RowNotFound,

    /// <summary>No embedding model is active, or the row's text has no vector yet.</summary>
    NotIndexed,

    /// <summary>Free-text search needs the active model loaded in this process.</summary>
    ModelUnavailable,
}

internal sealed record SimilarResult(SimilarOutcome Outcome, IReadOnlyList<RowHit> Hits);

/// <summary>Row search: filters, same event, similar text (SimHash) and similar meaning (embeddings), docs/plan.md 5.9.</summary>
internal sealed class RowSearchService(FbmcpDbContext db, EmbeddingIndexer indexer, IEmbedderProvider embedders)
{
    /// <summary>SimHash band search finds every row within this distance (four 16-bit bands).</summary>
    public const int MaxSimhashDistance = 3;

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
        if (!string.IsNullOrEmpty(f.Fields)) q = q.Where(r => EF.Functions.JsonContains(r.Fields, f.Fields));
        if (f.HashFailed == true) q = q.Where(r => r.HashOk == false);
        if (f.RowHash is not null) q = q.Where(r => r.RowHash == f.RowHash);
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

    /// <summary>Rows with the same row_hash: the same event in other runs, workflows or archive copies.</summary>
    public async Task<SimilarResult> SameEventAsync(long id, RowFilter f, int limit, CancellationToken ct)
    {
        if (await GetAsync(id, ct) is not { } row)
        {
            return new SimilarResult(SimilarOutcome.RowNotFound, []);
        }
        List<ReportRow> rows = await Apply(db.ReportRows.AsNoTracking(), f with { RowHash = row.RowHash })
            .Where(r => r.Id != id).OrderByDescending(r => r.ReceivedAt).Take(limit).ToListAsync(ct);
        return new SimilarResult(SimilarOutcome.Found, rows.Select(r => new RowHit(r, 0)).ToList());
    }

    /// <summary>Rows whose SimHash differs in at most <paramref name="maxDistance"/> bits (≤ 3).</summary>
    public async Task<SimilarResult> SimilarTextAsync(long id, int maxDistance, RowFilter f, int limit, CancellationToken ct)
    {
        if (await GetAsync(id, ct) is not { } row)
        {
            return new SimilarResult(SimilarOutcome.RowNotFound, []);
        }
        int d = Math.Clamp(maxDistance, 0, MaxSimhashDistance);
        long s = row.RowSimhash;
        int b0 = row.SimhashB0, b1 = row.SimhashB1, b2 = row.SimhashB2, b3 = row.SimhashB3;
        IQueryable<ReportRow> candidates = db.ReportRows.FromSql($"""
            SELECT * FROM report_rows
            WHERE (simhash_b0 = {b0} OR simhash_b1 = {b1} OR simhash_b2 = {b2} OR simhash_b3 = {b3})
              AND bit_count((row_simhash # {s})::bit(64)) <= {d}
            """).AsNoTracking();
        List<ReportRow> rows = await Apply(candidates, f).Where(r => r.Id != id)
            .OrderByDescending(r => r.ReceivedAt).Take(limit).ToListAsync(ct);
        return new SimilarResult(SimilarOutcome.Found, rows
            .Select(r => new RowHit(r, BitDistance(s, r.RowSimhash)))
            .OrderBy(h => h.Distance).ToList());
    }

    /// <summary>Rows near a row by embedding distance (cosine).</summary>
    public async Task<SimilarResult> SimilarMeaningAsync(long id, RowFilter f, int limit, CancellationToken ct)
    {
        if (await GetAsync(id, ct) is not { } row)
        {
            return new SimilarResult(SimilarOutcome.RowNotFound, []);
        }
        if (row.EmbeddingTextId is null || await indexer.ActiveModelAsync(ct) is not { } model)
        {
            return new SimilarResult(SimilarOutcome.NotIndexed, []);
        }
        Vector? v = await db.Embeddings.AsNoTracking()
            .Where(e => e.TextId == row.EmbeddingTextId && e.ModelId == model.Id)
            .Select(e => e.Vector).FirstOrDefaultAsync(ct);
        if (v is null)
        {
            return new SimilarResult(SimilarOutcome.NotIndexed, []);
        }
        List<RowHit> hits = await NearestRowsAsync(model, v, f, limit, ct);
        return new SimilarResult(SimilarOutcome.Found, hits.Where(h => h.Row.Id != id).ToList());
    }

    /// <summary>Rows near a free-text question, embedded with the active model.</summary>
    public async Task<SimilarResult> AskAsync(string question, RowFilter f, int limit, CancellationToken ct)
    {
        if (await indexer.ActiveModelAsync(ct) is not { } model)
        {
            return new SimilarResult(SimilarOutcome.NotIndexed, []);
        }
        if (embedders.Embedder is not { } embedder || embedder.ModelId != model.Id)
        {
            return new SimilarResult(SimilarOutcome.ModelUnavailable, []);
        }
        var v = new Vector(embedder.Embed([question])[0]);
        return new SimilarResult(SimilarOutcome.Found, await NearestRowsAsync(model, v, f, limit, ct));
    }

    private sealed record TextHit(byte[] TextId, double Distance);

    private async Task<List<RowHit>> NearestRowsAsync(EmbeddingModel model, Vector v, RowFilter f, int limit, CancellationToken ct)
    {
        // Nearest texts first (HNSW), then their rows with the filters. Many rows share a text, so a few
        // texts are fetched per wanted row; the dimension is a literal so the partial index matches.
        string d = model.Dimensions.ToString(CultureInfo.InvariantCulture);
        int texts = Math.Clamp(limit * 4, 20, 1000);
#pragma warning disable EF1002, EF1003 // Only the integer dimension is put into the SQL text.
        List<TextHit> nearest = await db.Database.SqlQueryRaw<TextHit>(
            $"SELECT text_id AS \"TextId\", (embedding::vector({d})) <=> @v AS \"Distance\" FROM embeddings " +
            $"WHERE model_id = @m ORDER BY (embedding::vector({d})) <=> @v LIMIT @k",
            new NpgsqlParameter("v", v), new NpgsqlParameter("m", model.Id), new NpgsqlParameter("k", texts))
            .ToListAsync(ct);
#pragma warning restore EF1002, EF1003
        if (nearest.Count == 0)
        {
            return [];
        }
        Dictionary<string, double> distance = nearest.ToDictionary(n => Convert.ToHexString(n.TextId), n => n.Distance);
        List<byte[]> ids = nearest.Select(n => n.TextId).ToList();
        List<ReportRow> rows = await Apply(db.ReportRows.AsNoTracking(), f)
            .Where(r => r.EmbeddingTextId != null && ids.Contains(r.EmbeddingTextId))
            .OrderByDescending(r => r.ReceivedAt).Take(limit * 4).ToListAsync(ct);
        return rows
            .Select(r => new RowHit(r, distance[Convert.ToHexString(r.EmbeddingTextId!)]))
            .OrderBy(h => h.Distance).ThenByDescending(h => h.Row.ReceivedAt)
            .Take(limit).ToList();
    }

    internal static int BitDistance(long a, long b) => System.Numerics.BitOperations.PopCount(unchecked((ulong)(a ^ b)));

    internal static string EscapeLike(string s) => s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    public static string HashHex(ReportRow r)
    {
        ArgumentNullException.ThrowIfNull(r);
        return RowHashes.ToHex(r.RowHash);
    }
}
