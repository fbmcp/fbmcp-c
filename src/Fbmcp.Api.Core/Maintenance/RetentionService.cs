// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Fbmcp.Api.Core.Maintenance;

internal sealed record RetentionReport(long RunEvents, long Runs, long AuditEntries, long Summaries, IReadOnlyList<string> Partitions, long Usage = 0);

/// <summary>Deletes what is older than the configured periods (docs/features/retention.md). 0 keeps forever.</summary>
internal sealed class RetentionService(FbmcpDbContext db, TimeProvider time, PartitionService partitions, IOptions<RetentionOptions> options)
{
    private const int Batch = 5000;

    public async Task<RetentionReport> RunAsync(CancellationToken ct)
    {
        RetentionOptions o = options.Value;
        DateTimeOffset now = time.GetUtcNow();
        long events = 0, runs = 0, audit = 0, summaries = 0, usage = 0;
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
            // Finished runs only; their events, summaries and ingest records go with them (cascade). Their rows have
            // no foreign key (it cost 6.1 µs per stored row), so they are deleted here, in the same statement.
            DateTimeOffset before = now.AddDays(-o.RunResultsDays);
            runs = await InBatches(() => db.Database.ExecuteSqlAsync($"""
                WITH doomed AS (
                    SELECT r.run_id FROM runs r
                    WHERE COALESCE(r.finished_at, r.last_event_at, r.created_at) < {before}
                      AND NOT EXISTS (SELECT 1 FROM work_items w WHERE w.work_id = r.work_id AND w.status = 'claimed')
                    LIMIT {Batch}),
                s AS (DELETE FROM row_segments WHERE run_id IN (SELECT run_id FROM doomed)),
                c AS (DELETE FROM row_rollup_1m WHERE run_id IN (SELECT run_id FROM doomed)),
                v AS (DELETE FROM row_rollup_num_1m WHERE run_id IN (SELECT run_id FROM doomed)),
                u AS (DELETE FROM rule_rollup_1m WHERE run_id IN (SELECT run_id FROM doomed))
                DELETE FROM runs WHERE run_id IN (SELECT run_id FROM doomed)
                """, ct));
        }
        if (o.SummariesDays > 0)
        {
            DateTimeOffset before = now.AddDays(-o.SummariesDays);
            summaries = await InBatches(() => db.Database.ExecuteSqlAsync($"""
                DELETE FROM run_summaries WHERE ctid IN (SELECT ctid FROM run_summaries WHERE received_at < {before} LIMIT {Batch})
                """, ct));
            await InBatches(() => db.Database.ExecuteSqlAsync($"""
                DELETE FROM run_categories WHERE ctid IN (SELECT ctid FROM run_categories WHERE received_at < {before} LIMIT {Batch})
                """, ct));
            await InBatches(() => db.Database.ExecuteSqlAsync($"""
                DELETE FROM run_measures WHERE ctid IN (SELECT ctid FROM run_measures WHERE received_at < {before} LIMIT {Batch})
                """, ct));
            await InBatches(() => db.Database.ExecuteSqlAsync($"""
                DELETE FROM run_subject_dims WHERE ctid IN (SELECT ctid FROM run_subject_dims WHERE received_at < {before} LIMIT {Batch})
                """, ct));
            await InBatches(() => db.Database.ExecuteSqlAsync($"""
                DELETE FROM snapshot_digests WHERE ctid IN (SELECT ctid FROM snapshot_digests WHERE run_at < {before} LIMIT {Batch})
                """, ct));
            await InBatches(() => db.Database.ExecuteSqlAsync($"""
                DELETE FROM run_rule_summaries WHERE ctid IN (SELECT ctid FROM run_rule_summaries WHERE received_at < {before} LIMIT {Batch})
                """, ct));
        }
        if (o.ReportRowsDays > 0)
        {
            dropped = await partitions.DropBeforeAsync(now.AddDays(-o.ReportRowsDays), ct);
        }
        if (o.UsageDays > 0)
        {
            DateTimeOffset before = now.AddDays(-o.UsageDays);
            usage = await InBatches(() => db.Database.ExecuteSqlAsync($"""
                DELETE FROM usage_events WHERE ctid IN (SELECT ctid FROM usage_events WHERE time < {before} LIMIT {Batch})
                """, ct));
        }
        if (o.AuditDays > 0)
        {
            DateTimeOffset before = now.AddDays(-o.AuditDays);
            audit = await InBatches(async () =>
            {
                // The append-only trigger lets only this session setting delete (docs/database.md).
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                await db.Database.ExecuteSqlAsync($"SELECT set_config('fbmcpc.retention', 'on', true)", ct);
                int n = await db.Database.ExecuteSqlAsync($"""
                    DELETE FROM audit_entries WHERE ctid IN (SELECT ctid FROM audit_entries WHERE received_at < {before} LIMIT {Batch})
                    """, ct);
                await tx.CommitAsync(ct);
                return n;
            });
        }
        return new RetentionReport(events, runs, audit, summaries, dropped, usage);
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
