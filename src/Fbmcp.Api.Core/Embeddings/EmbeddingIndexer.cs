// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.RegularExpressions;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;
using Pgvector;

namespace Fbmcp.Api.Core.Embeddings;

/// <summary>
/// Makes the vectors of embedding texts in the background, one model at a time (docs/plan.md 5.9).
/// A new model indexes while the old one serves searches, then takes over.
/// </summary>
internal sealed partial class EmbeddingIndexer(FbmcpDbContext db, TimeProvider time)
{
    /// <summary>Registers the model and its HNSW index. The first model ever is active at once.</summary>
    public async Task EnsureModelAsync(IEmbedder embedder, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(embedder);
        DateTimeOffset now = time.GetUtcNow();
        EmbeddingModel? model = await db.EmbeddingModels.FirstOrDefaultAsync(m => m.Id == embedder.ModelId, ct);
        bool anyActive = await db.EmbeddingModels.AnyAsync(m => m.Status == EmbeddingModelStatus.Active && m.Id != embedder.ModelId, ct);
        if (model is null)
        {
            model = new EmbeddingModel
            {
                Id = embedder.ModelId,
                Dimensions = embedder.Dimensions,
                FileSha256 = embedder.FileSha256,
                Status = anyActive ? EmbeddingModelStatus.Indexing : EmbeddingModelStatus.Active,
                CreatedAt = now,
                ActivatedAt = anyActive ? null : now,
            };
            db.EmbeddingModels.Add(model);
        }
        else if (model.FileSha256 != embedder.FileSha256 || model.Dimensions != embedder.Dimensions)
        {
            // Same id, other file: its vectors are stale. Start over under this id.
            await db.Embeddings.Where(e => e.ModelId == model.Id).ExecuteDeleteAsync(ct);
            model.FileSha256 = embedder.FileSha256;
            model.Dimensions = embedder.Dimensions;
            model.Status = anyActive ? EmbeddingModelStatus.Indexing : EmbeddingModelStatus.Active;
        }
        else if (model.Status == EmbeddingModelStatus.Retired)
        {
            model.Status = anyActive ? EmbeddingModelStatus.Indexing : EmbeddingModelStatus.Active;
        }
        await db.SaveChangesAsync(ct);
#pragma warning disable EF1002 // The id is checked against a safe pattern and the dimension is an integer.
        await db.Database.ExecuteSqlRawAsync(IndexSql(model.Id, model.Dimensions), ct);
#pragma warning restore EF1002
    }

    /// <summary>Embeds one batch of texts that have no vector for this model. Returns how many.</summary>
    public async Task<int> IndexBatchAsync(IEmbedder embedder, int batchSize, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(embedder);
        // Fetch unembedded texts without holding any row lock across CPU-bound ONNX inference.
        List<EmbeddingText> texts = await db.EmbeddingTexts.FromSql($"""
            SELECT t.* FROM embedding_texts t
            WHERE NOT EXISTS (SELECT 1 FROM embeddings e WHERE e.text_id = t.id AND e.model_id = {embedder.ModelId})
            ORDER BY t.created_at
            LIMIT {batchSize}
            """).AsNoTracking().ToListAsync(ct);
        if (texts.Count == 0)
        {
            await ActivateIfCompleteAsync(embedder.ModelId, ct);
            return 0;
        }
        float[][] vectors = embedder.Embed(texts.Select(t => t.Text).ToList());
        DateTimeOffset now = time.GetUtcNow();
        byte[][] ids = texts.Select(t => t.Id).ToArray();

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Lock only with FOR KEY SHARE (compatible with ingest) and skip texts deleted by retention or already embedded.
        List<byte[]> liveIds = await db.Database.SqlQuery<byte[]>($"""
            SELECT t.id AS "Value" FROM embedding_texts t
            WHERE t.id = ANY({ids})
              AND NOT EXISTS (SELECT 1 FROM embeddings e WHERE e.text_id = t.id AND e.model_id = {embedder.ModelId})
            ORDER BY t.id
            FOR KEY SHARE OF t
            """).ToListAsync(ct);
        var liveSet = new HashSet<string>(liveIds.Select(Convert.ToHexString), StringComparer.Ordinal);
        int added = 0;
        for (int i = 0; i < texts.Count; i++)
        {
            if (liveSet.Contains(Convert.ToHexString(texts[i].Id)))
            {
                db.Embeddings.Add(new Embedding { TextId = texts[i].Id, ModelId = embedder.ModelId, Vector = new Vector(vectors[i]), CreatedAt = now });
                added++;
            }
        }
        if (added > 0)
        {
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
        db.ChangeTracker.Clear();
        return added;
    }

    /// <summary>An indexing model with every text embedded becomes the active one; the old one is retired and its vectors deleted.</summary>
    private async Task ActivateIfCompleteAsync(string modelId, CancellationToken ct)
    {
        EmbeddingModel? model = await db.EmbeddingModels.FirstOrDefaultAsync(m => m.Id == modelId, ct);
        if (model is not { Status: EmbeddingModelStatus.Indexing })
        {
            return;
        }
        DateTimeOffset now = time.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        List<string> retired = await db.EmbeddingModels.Where(m => m.Status == EmbeddingModelStatus.Active).Select(m => m.Id).ToListAsync(ct);
        await db.EmbeddingModels.Where(m => retired.Contains(m.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, EmbeddingModelStatus.Retired), ct);
        await db.Embeddings.Where(e => retired.Contains(e.ModelId)).ExecuteDeleteAsync(ct);
        model.Status = EmbeddingModelStatus.Active;
        model.ActivatedAt = now;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>The model searches use, or null when none is ready.</summary>
    public Task<EmbeddingModel?> ActiveModelAsync(CancellationToken ct) =>
        db.EmbeddingModels.AsNoTracking().FirstOrDefaultAsync(m => m.Status == EmbeddingModelStatus.Active, ct);

    /// <summary>One partial HNSW index per model, on the vector cast to the model's dimension.</summary>
    internal static string IndexSql(string modelId, int dimensions)
    {
        if (!SafeId().IsMatch(modelId) || dimensions is < 1 or > 16000)
        {
            throw new ArgumentException($"model id '{modelId}' must be letters, digits, '.', '_' or '-', and dimensions 1-16000");
        }
        string name = "ix_embeddings_hnsw_" + IndexName(modelId);
        string d = dimensions.ToString(CultureInfo.InvariantCulture);
        return $"CREATE INDEX IF NOT EXISTS {name} ON embeddings USING hnsw ((embedding::vector({d})) vector_cosine_ops) WHERE model_id = '{modelId}'";
    }

    internal static string IndexName(string modelId) => NonWord().Replace(modelId.ToLowerInvariant(), "_");

    [GeneratedRegex("^[A-Za-z0-9._-]{1,64}$")] private static partial Regex SafeId();
    [GeneratedRegex("[^a-z0-9_]")] private static partial Regex NonWord();
}
