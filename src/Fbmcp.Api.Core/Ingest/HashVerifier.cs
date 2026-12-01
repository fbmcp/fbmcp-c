// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Buffers;
using System.Collections.Concurrent;
using System.Text.Json;
using Fbmcp.Api.Core.Hashing;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.Core.Ingest;

/// <summary>Verifies row_hash asynchronously for rows ingested with VerifyHashOnIngest = false.</summary>
internal sealed class HashVerifier(FbmcpDbContext db)
{
    public async Task<int> VerifyBatchAsync(int batchSize, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        List<ReportRow> pending = await db.ReportRows.FromSql($"""
            SELECT * FROM report_rows
            WHERE hash_ok IS NULL AND hash_version = {RowHashes.Version}
            ORDER BY id
            LIMIT {batchSize}
            FOR UPDATE SKIP LOCKED
            """).AsNoTracking().ToListAsync(ct);

        if (pending.Count == 0)
        {
            await tx.CommitAsync(ct);
            return 0;
        }

        int count = pending.Count;
        bool[] results = new bool[count];
        void CheckRange(int start, int end)
        {
            var scratch = new ArrayBufferWriter<byte>(2048);
            for (int i = start; i < end; i++)
            {
                ReportRow r = pending[i];
                using JsonDocument attrsDoc = JsonDocument.Parse(string.IsNullOrEmpty(r.Attrs) ? "{}" : r.Attrs);
                byte[] expected = RowHashes.RowHashBytes(
                    attrsDoc.RootElement, r.EventDate, r.File, r.InnerArchive, r.Line, r.Raw, r.Terminal, r.EventTime, r.EventTs, scratch);
                results[i] = expected.AsSpan().SequenceEqual(r.RowHash);
            }
        }

        if (count >= 64)
        {
            Parallel.ForEach(Partitioner.Create(0, count), new ParallelOptions { MaxDegreeOfParallelism = 4 }, range => CheckRange(range.Item1, range.Item2));
        }
        else
        {
            CheckRange(0, count);
        }

        long[] ids = new long[count];
        DateTimeOffset[] receivedAt = new DateTimeOffset[count];
        var mismatchesByRun = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
        {
            ids[i] = pending[i].Id;
            receivedAt[i] = pending[i].ReceivedAt;
            if (!results[i])
            {
                string runId = pending[i].RunId;
                mismatchesByRun[runId] = mismatchesByRun.TryGetValue(runId, out int cur) ? cur + 1 : 1;
            }
        }

        await db.Database.ExecuteSqlAsync($"""
            UPDATE report_rows r SET hash_ok = x.ok
            FROM unnest({ids}::bigint[], {receivedAt}::timestamptz[], {results}::boolean[]) AS x(id, recv, ok)
            WHERE r.id = x.id AND r.received_at = x.recv
            """, ct);

        foreach ((string runId, int bad) in mismatchesByRun.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            await db.Database.ExecuteSqlAsync($"""
                UPDATE runs SET hash_mismatch_count = hash_mismatch_count + {bad}
                WHERE run_id = {runId}
                """, ct);
        }

        await tx.CommitAsync(ct);
        return count;
    }
}
