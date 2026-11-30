// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Fbmcp.Api.Core.Maintenance;

internal sealed record RetentionReport(long RunEvents, long Runs, long AuditEntries, long Summaries, IReadOnlyList<string> Partitions, long EmbeddingTexts);

/// <summary>Deletes what is older than the configured periods (Q5, docs/plan.md 5.7). 0 keeps forever.</summary>
internal sealed class RetentionService(FbmcpDbContext db, TimeProvider time, PartitionService partitions, IOptions<RetentionOptions> options)
{
    private const int Batch = 5000;

    public async Task<RetentionReport> RunAsync(CancellationToken ct)
    {
        RetentionOptions o = options.Value;
        DateTimeOffset now = time.GetUtcNow();
        long events = 0, runs = 0, audit = 0, summaries = 0, texts = 0;
        IReadOnlyList<string> dropped = [];

        if (o.RunEventsDays > 0)
        {
            DateTimeOffset before = now.AddDays(-o.RunEventsDays);
            events = await InBatches(() => db.Database.ExecuteSqlAsync($"""
                DELETE FROM run_events WHERE ctid IN (SELECT ctid FROM run_events WHERE received_at < {before} LIMIT {Batch})
                """, ct));
        }
        if (o.RunResultsDays > 0)
        {
            // Finished runs only; their events, rows, summaries and ingest records go with them (cascade).
            DateTimeOffset before = now.AddDays(-o.RunResultsDays);
            runs = await InBatches(() => db.Database.ExecuteSqlAsync($"""
                DELETE FROM runs WHERE run_id IN (
                    SELECT r.run_id FROM runs r
                    WHERE COALESCE(r.finished_at, r.last_event_at, r.created_at) < {before}
                      AND NOT EXISTS (SELECT 1 FROM work_items w WHERE w.work_id = r.work_id AND w.status = 'claimed')
                    LIMIT {Batch})
                """, ct));
        }
        if (o.SummariesDays > 0)
        {
            DateTimeOffset before = now.AddDays(-o.SummariesDays);
            summaries = await InBatches(() => db.Database.ExecuteSqlAsync($"""
                DELETE FROM run_summaries WHERE ctid IN (SELECT ctid FROM run_summaries WHERE received_at < {before} LIMIT {Batch})
                """, ct));
        }
        if (o.ReportRowsDays > 0)
        {
            dropped = await partitions.DropBeforeAsync(now.AddDays(-o.ReportRowsDays), ct);
        }
        if (o.AuditDays > 0)
        {
            DateTimeOffset before = now.AddDays(-o.AuditDays);
            audit = await InBatches(async () =>
            {
                // The append-only trigger lets only this session setting delete (docs/plan.md 4.3).
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                await db.Database.ExecuteSqlAsync($"SELECT set_config('fbmcpc.retention', 'on', true)", ct);
                int n = await db.Database.ExecuteSqlAsync($"""
                    DELETE FROM audit_entries WHERE ctid IN (SELECT ctid FROM audit_entries WHERE received_at < {before} LIMIT {Batch})
                    """, ct);
                await tx.CommitAsync(ct);
                return n;
            });
        }
        if (dropped.Count > 0 || runs > 0)
        {
            // Texts no row points at any more, with their vectors (cascade). A day of grace for rows still arriving.
            DateTimeOffset before = now.AddDays(-1);
            texts = await InBatches(() => db.Database.ExecuteSqlAsync($"""
                DELETE FROM embedding_texts WHERE id IN (
                    SELECT t.id FROM embedding_texts t
                    WHERE t.created_at < {before} AND NOT EXISTS (SELECT 1 FROM report_rows r WHERE r.embedding_text_id = t.id)
                    LIMIT {Batch})
                """, ct));
        }
        return new RetentionReport(events, runs, audit, summaries, dropped, texts);
    }

    private static async Task<long> InBatches(Func<Task<int>> step)
    {
        long total = 0;
        int n;
        do
        {
            n = await step();
            total += n;
        }
        while (n >= Batch);
        return total;
    }
}
