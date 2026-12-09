// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Npgsql;
using NpgsqlTypes;

namespace Fbmcp.Api.Core.Segments;

/// <summary>Writes segments and their rollups with binary COPY, inside the caller's transaction.</summary>
internal static class SegmentStore
{
    public static async Task<long[]> NextIdsAsync(NpgsqlConnection conn, int count, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT nextval('row_segments_seg_id_seq') FROM generate_series(1, $1)", conn);
        cmd.Parameters.Add(new NpgsqlParameter { Value = count, NpgsqlDbType = NpgsqlDbType.Integer });
        var ids = new long[count];
        int i = 0;
        await using NpgsqlDataReader r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) ids[i++] = r.GetInt64(0);
        return ids;
    }

    public static async Task CopyAsync(
        NpgsqlConnection conn, SegmentRequestHeader h, IReadOnlyList<SegmentMeta> segments, long[] ids, int[] sourceKeys,
        DateTimeOffset now, CancellationToken ct)
    {
        await using (NpgsqlBinaryImporter w = await conn.BeginBinaryImportAsync("""
            COPY row_segments (seg_id, event_day, run_id, workflow, source_key, instance, cycle_id, backup_dir, workflow_revision,
                config_hash, request, received_at, row_count, timed_rows, ts_min, ts_max, attrs, tags, open_attrs, raw_length, data, rule)
            FROM STDIN (FORMAT BINARY)
            """, ct))
        {
            for (int s = 0; s < segments.Count; s++)
            {
                SegmentMeta m = segments[s];
                w.StartRow();
                w.Write(ids[s], NpgsqlDbType.Bigint);
                w.Write(m.EventDay, NpgsqlDbType.Date);
                w.Write(h.RunId, NpgsqlDbType.Char);
                w.Write(h.Workflow, NpgsqlDbType.Varchar);
                w.Write(sourceKeys[s], NpgsqlDbType.Integer);
                w.Write(h.Instance, NpgsqlDbType.Varchar);
                w.Write(h.CycleId, NpgsqlDbType.Varchar);
                w.Write(h.BackupDir, NpgsqlDbType.Text);
                if (h.Revision is { } rev) w.Write(rev, NpgsqlDbType.Bigint);
                else w.WriteNull();
                w.Write(h.ConfigHash, NpgsqlDbType.Varchar);
                w.Write(h.Request, NpgsqlDbType.Bigint);
                w.Write(now, NpgsqlDbType.TimestampTz);
                w.Write(m.Rows, NpgsqlDbType.Integer);
                w.Write(m.TimedRows, NpgsqlDbType.Integer);
                w.Write(m.TsMin, NpgsqlDbType.Bigint);
                w.Write(m.TsMax, NpgsqlDbType.Bigint);
                w.Write(m.Attrs, NpgsqlDbType.Array | NpgsqlDbType.Text);
                w.Write(m.Tags(), NpgsqlDbType.Array | NpgsqlDbType.Text);
                w.Write(m.OpenAttrs(), NpgsqlDbType.Array | NpgsqlDbType.Text);
                w.Write(m.RawLength, NpgsqlDbType.Integer);
                w.Write(m.Data, NpgsqlDbType.Bytea);
                w.Write(h.Rule, NpgsqlDbType.Varchar);
            }
            await w.CompleteAsync(ct);
        }

        await using (NpgsqlBinaryImporter w = await conn.BeginBinaryImportAsync(
            "COPY row_rollup_1m (run_id, workflow, source_key, minute, n, rule) FROM STDIN (FORMAT BINARY)", ct))
        {
            for (int s = 0; s < segments.Count; s++)
            {
                foreach ((long minute, int count) in segments[s].Minutes)
                {
                    w.StartRow();
                    w.Write(h.RunId, NpgsqlDbType.Char);
                    w.Write(h.Workflow, NpgsqlDbType.Varchar);
                    w.Write(sourceKeys[s], NpgsqlDbType.Integer);
                    w.Write(minute, NpgsqlDbType.Bigint);
                    w.Write(count, NpgsqlDbType.Integer);
                    w.Write(h.Rule, NpgsqlDbType.Varchar);
                }
            }
            await w.CompleteAsync(ct);
        }

        if (h.Rule.Length > 0) await CopyRuleStatsAsync(conn, h, segments, sourceKeys, ct);

        if (!segments.Any(m => m.Numbers.Length > 0)) return;
        await using (NpgsqlBinaryImporter w = await conn.BeginBinaryImportAsync("""
            COPY row_rollup_num_1m (run_id, workflow, source_key, attr, minute, n, vmin, vmax, vsum,
                first_ts, first_id, vfirst, last_ts, last_id, vlast, rule) FROM STDIN (FORMAT BINARY)
            """, ct))
        {
            for (int s = 0; s < segments.Count; s++)
            {
                SegmentMeta m = segments[s];
                long baseId = ids[s] << SegmentFormat.IdShift;
                // A rule row's step offsets, step lines and end time get no rollup (RuleColumns).
                HashSet<string>? names = h.Rule.Length > 0 ? new HashSet<string>(m.Attrs, StringComparer.Ordinal) : null;
                foreach (NumberStat n in m.Numbers)
                {
                    if (names is not null && RuleColumns.IsBookkeeping(m.Attrs[n.Attr], names)) continue;
                    w.StartRow();
                    w.Write(h.RunId, NpgsqlDbType.Char);
                    w.Write(h.Workflow, NpgsqlDbType.Varchar);
                    w.Write(sourceKeys[s], NpgsqlDbType.Integer);
                    w.Write(m.Attrs[n.Attr], NpgsqlDbType.Text);
                    w.Write(n.Minute, NpgsqlDbType.Bigint);
                    w.Write(n.Count, NpgsqlDbType.Integer);
                    w.Write(n.Min, NpgsqlDbType.Double);
                    w.Write(n.Max, NpgsqlDbType.Double);
                    w.Write(n.Sum, NpgsqlDbType.Double);
                    w.Write(n.FirstTs, NpgsqlDbType.Bigint);
                    w.Write(baseId + n.FirstPos, NpgsqlDbType.Bigint);
                    w.Write(n.First, NpgsqlDbType.Double);
                    w.Write(n.LastTs, NpgsqlDbType.Bigint);
                    w.Write(baseId + n.LastPos, NpgsqlDbType.Bigint);
                    w.Write(n.Last, NpgsqlDbType.Double);
                    w.Write(h.Rule, NpgsqlDbType.Varchar);
                }
            }
            await w.CompleteAsync(ct);
        }
    }

    /// <summary>A rule segment's instances per minute and outcome, into rule_rollup_1m (docs/features/rules.md).</summary>
    private static async Task CopyRuleStatsAsync(
        NpgsqlConnection conn, SegmentRequestHeader h, IReadOnlyList<SegmentMeta> segments, int[] sourceKeys, CancellationToken ct)
    {
        await using NpgsqlBinaryImporter w2 = await conn.BeginBinaryImportAsync("""
            COPY rule_rollup_1m (run_id, workflow, rule, outcome, source_key, minute, n, dur_n, dur_sum, dur_min, dur_max, sketch)
            FROM STDIN (FORMAT BINARY)
            """, ct);
        for (int s = 0; s < segments.Count; s++)
        {
            foreach (RuleStat r in segments[s].RuleStats)
            {
                w2.StartRow();
                w2.Write(h.RunId, NpgsqlDbType.Char);
                w2.Write(h.Workflow, NpgsqlDbType.Varchar);
                w2.Write(h.Rule, NpgsqlDbType.Varchar);
                w2.Write(r.Outcome, NpgsqlDbType.Varchar);
                w2.Write(sourceKeys[s], NpgsqlDbType.Integer);
                w2.Write(r.Minute, NpgsqlDbType.Bigint);
                w2.Write(r.Count, NpgsqlDbType.Integer);
                w2.Write(r.DurCount, NpgsqlDbType.Integer);
                w2.Write(r.DurSum, NpgsqlDbType.Bigint);
                w2.Write(r.DurMin, NpgsqlDbType.Bigint);
                w2.Write(r.DurMax, NpgsqlDbType.Bigint);
                if (r.DurCount == 0)
                {
                    w2.WriteNull();
                }
                else
                {
                    var sketch = new Rules.RuleSketch();
                    foreach ((int bucket, long count) in r.Buckets) sketch.Add(bucket, count);
                    w2.Write(sketch.ToJson(), NpgsqlDbType.Jsonb);
                }
            }
        }
        await w2.CompleteAsync(ct);
    }

    public static async Task UpsertSubjectDimsAsync(
        NpgsqlConnection conn, string runId, string workflow,
        IReadOnlyDictionary<(string Subject, string Dimension, string Value), long> counts,
        DateTimeOffset now, CancellationToken ct)
    {
        if (counts.Count == 0) return;
        int n = counts.Count;
        var subjects = new string[n];
        var dims = new string[n];
        var vals = new string[n];
        var ns = new long[n];
        int k = 0;
        foreach (((string s, string d, string v), long cnt) in counts)
        {
            subjects[k] = s;
            dims[k] = d;
            vals[k] = v;
            ns[k] = cnt;
            k++;
        }
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO run_subject_dims (run_id, workflow, subject, dimension, value, n, received_at)
            SELECT $1, $2, s, d, v, cnt, $7
            FROM UNNEST($3::text[], $4::text[], $5::text[], $6::bigint[]) AS t(s, d, v, cnt)
            ON CONFLICT (run_id, subject, dimension, value) DO UPDATE
                SET n = run_subject_dims.n + EXCLUDED.n
            """, conn);
        cmd.Parameters.Add(new NpgsqlParameter { Value = runId, NpgsqlDbType = NpgsqlDbType.Char });
        cmd.Parameters.Add(new NpgsqlParameter { Value = workflow, NpgsqlDbType = NpgsqlDbType.Varchar });
        cmd.Parameters.Add(new NpgsqlParameter { Value = subjects, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
        cmd.Parameters.Add(new NpgsqlParameter { Value = dims, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
        cmd.Parameters.Add(new NpgsqlParameter { Value = vals, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
        cmd.Parameters.Add(new NpgsqlParameter { Value = ns, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bigint });
        cmd.Parameters.Add(new NpgsqlParameter { Value = now, NpgsqlDbType = NpgsqlDbType.TimestampTz });
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
