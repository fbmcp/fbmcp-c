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
                config_hash, request, received_at, row_count, timed_rows, ts_min, ts_max, attrs, tags, open_attrs, raw_length, data)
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
            }
            await w.CompleteAsync(ct);
        }

        await using (NpgsqlBinaryImporter w = await conn.BeginBinaryImportAsync(
            "COPY row_rollup_1m (run_id, workflow, source_key, minute, n) FROM STDIN (FORMAT BINARY)", ct))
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
                }
            }
            await w.CompleteAsync(ct);
        }

        if (!segments.Any(m => m.Numbers.Length > 0)) return;
        await using (NpgsqlBinaryImporter w = await conn.BeginBinaryImportAsync("""
            COPY row_rollup_num_1m (run_id, workflow, source_key, attr, minute, n, vmin, vmax, vsum,
                first_ts, first_id, vfirst, last_ts, last_id, vlast) FROM STDIN (FORMAT BINARY)
            """, ct))
        {
            for (int s = 0; s < segments.Count; s++)
            {
                SegmentMeta m = segments[s];
                long baseId = ids[s] << SegmentFormat.IdShift;
                foreach (NumberStat n in m.Numbers)
                {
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
                }
            }
            await w.CompleteAsync(ct);
        }
    }
}
