// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Api.Core.Configs;
using Fbmcp.Api.Core.Segments;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace Fbmcp.Api.Core.Dedupe;

/// <summary>One UTC day's measure of one dimension value as it stood at a time. Mean is null for the row count.</summary>
internal sealed record AsOfTotal(string Day, string Value, long N, double Sum, double? Mean);

internal enum AsOfOutcome { Ok, NotDedupe, Personal }

/// <summary>
/// A dedupe workflow's measures as they stood at a time (docs/features/measures.md): what pace needs, such as the
/// bookings held for each stay day as of each earlier day. A row version counts when the run that read it had ended
/// by then and no newer version had replaced it yet: the rows stored now, and the replaced ones in <c>row_history</c>.
/// Personal fields are refused.
/// </summary>
internal sealed class AsOfTotals(FbmcpDbContext db, Datasets datasets, TimeProvider time)
{
    public const int MaxDays = 400;

    public async Task<(AsOfOutcome Outcome, IReadOnlyList<AsOfTotal> Items)> ListAsync(
        string workflow, DateTimeOffset asOf, string dimension, string measure, DateOnly from, DateOnly to, CancellationToken ct)
    {
        string? config = await db.Workflows.AsNoTracking().Where(w => w.Id == workflow)
            .Join(db.WorkflowRevisions.AsNoTracking(), w => new { w.Id, Rev = w.LatestRevision }, r => new { Id = r.WorkflowId, Rev = r.Revision }, (w, r) => r.Config)
            .FirstOrDefaultAsync(ct);
        DedupeSpec spec = config is null ? DedupeSpec.None : DedupeSpec.Of(config);
        if (!spec.Dedupe) return (AsOfOutcome.NotDedupe, []);
        HashSet<string> personal = (await datasets.PersonalAsync([workflow], ct)).GetValueOrDefault(workflow) ?? [];
        if (personal.Contains(dimension) || personal.Contains(measure)) return (AsOfOutcome.Personal, []);

        await db.Database.OpenConnectionAsync(ct);
        var conn = (NpgsqlConnection)db.Database.GetDbConnection();
        var totals = new TotalsBuilder(spec, time.GetUtcNow());
        await foreach (StoredSegment s in VisibleAsync(conn, workflow, asOf, from, to, ct))
        {
            totals.Add(s);
        }
        var sums = new Dictionary<(string Day, string Value), (long N, double Sum)>();
        foreach (RunMeasure m in totals.TakeMeasures(workflow, "", timed: null))
        {
            if (m.Dimension != dimension || m.Measure != measure) continue;
            var key = (m.Day, m.Value);
            (long N, double Sum) cur = sums.GetValueOrDefault(key);
            sums[key] = (cur.N + m.N, cur.Sum + m.Sum);
        }
        return (AsOfOutcome.Ok, [.. sums
            .OrderBy(x => x.Key.Day, StringComparer.Ordinal).ThenBy(x => x.Key.Value, StringComparer.Ordinal)
            .Select(x => new AsOfTotal(x.Key.Day, x.Key.Value, x.Value.N, x.Value.Sum,
                measure.Length == 0 || x.Value.N == 0 ? null : x.Value.Sum / x.Value.N))]);
    }

    /// <summary>The match row versions visible at <paramref name="asOf"/> on the UTC days from..to.</summary>
    private static async IAsyncEnumerable<StoredSegment> VisibleAsync(
        NpgsqlConnection conn, string workflow, DateTimeOffset asOf, DateOnly from, DateOnly to,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        // Current rows of runs deduped by then; replaced rows that were still current then.
        const string sql = """
            SELECT s.seg_id, s.event_day, s.run_id, s.source_key, s.attrs, s.raw_length, s.data,
                   so.terminal, so.archive, so.inner_archive, so.file, r.finished_at
            FROM row_segments s
            JOIN runs r ON r.run_id = s.run_id
            JOIN sources so ON so.source_key = s.source_key
            WHERE s.workflow = $1 AND s.rule = '' AND s.event_day BETWEEN $3 AND $4
              AND r.dedupe = 'done' AND r.finished_at <= $2
            UNION ALL
            SELECT h.seg_id, h.event_day, h.run_id, h.source_key, h.attrs, h.raw_length, h.data,
                   so.terminal, so.archive, so.inner_archive, so.file, r.finished_at
            FROM row_history h
            JOIN runs r ON r.run_id = h.run_id
            JOIN sources so ON so.source_key = h.source_key
            WHERE h.workflow = $1 AND h.rule = '' AND h.event_day BETWEEN $3 AND $4
              AND r.finished_at <= $2 AND h.replaced_at > $2
            """;
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.Add(new NpgsqlParameter { Value = workflow, NpgsqlDbType = NpgsqlDbType.Varchar });
        cmd.Parameters.Add(new NpgsqlParameter { Value = asOf, NpgsqlDbType = NpgsqlDbType.TimestampTz });
        cmd.Parameters.Add(new NpgsqlParameter { Value = from, NpgsqlDbType = NpgsqlDbType.Date });
        cmd.Parameters.Add(new NpgsqlParameter { Value = to, NpgsqlDbType = NpgsqlDbType.Date });
        await using NpgsqlDataReader r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            string[] attrs = r.GetFieldValue<string[]>(4);
            DateTimeOffset finished = r.GetFieldValue<DateTimeOffset>(11);
            yield return new StoredSegment(
                r.GetInt64(0), r.GetFieldValue<DateOnly>(1), r.GetString(2).TrimEnd(), r.GetInt32(3), "", "", "", null, "", 0,
                finished, r.GetString(7), r.GetString(8), r.GetString(9), r.GetString(10), finished,
                SegmentData.Decode(r.GetFieldValue<byte[]>(6), attrs));
        }
    }
}
