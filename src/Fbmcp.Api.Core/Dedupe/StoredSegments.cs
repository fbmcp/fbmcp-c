// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Api.Core.Segments;
using Npgsql;
using NpgsqlTypes;

namespace Fbmcp.Api.Core.Dedupe;

/// <summary>One stored match segment, decoded, with what its row in <c>row_segments</c> says about it.</summary>
internal sealed record StoredSegment(
    long SegId, DateOnly Day, string RunId, int SourceKey, string Instance, string CycleId, string BackupDir, long? Revision,
    string ConfigHash, long Request, DateTimeOffset ReceivedAt, string Terminal, string Archive, string InnerArchive,
    string File, DateTimeOffset RunFinishedAt, SegmentData Data, string Rule = "");

/// <summary>
/// Reads segments of finished runs that were not dropped, decoded whole: the match rows (rule ""), one rule's flow
/// instances, or (rule null) every rule's.
/// </summary>
internal static class StoredSegments
{
    private const string Select = """
        SELECT s.seg_id, s.event_day, s.run_id, s.source_key, s.instance, s.cycle_id, s.backup_dir, s.workflow_revision,
               s.config_hash, s.request, s.received_at, s.attrs, s.raw_length, s.data,
               so.terminal, so.archive, so.inner_archive, so.file, r.finished_at, s.rule
        FROM row_segments s
        JOIN sources so ON so.source_key = s.source_key
        JOIN runs r ON r.run_id = s.run_id
        WHERE s.workflow = $1 AND (CASE WHEN $3::text IS NULL THEN s.rule <> '' ELSE s.rule = $3 END)
          AND r.finished_at IS NOT NULL AND r.dedupe IS DISTINCT FROM 'dropped'
        """;

    /// <summary>The workflow's segments of these UTC days, without those of runs that wait for their dedupe, except <paramref name="batch"/>.</summary>
    public static Task<List<StoredSegment>> OfDaysAsync(NpgsqlConnection conn, string workflow, string? rule, IReadOnlyCollection<DateOnly> days, string[] batch, CancellationToken ct) =>
        days.Count == 0 ? Task.FromResult(new List<StoredSegment>())
            : ReadAsync(conn, Select + " AND s.event_day = ANY($2) AND (r.dedupe IS DISTINCT FROM 'pending' OR r.run_id = ANY($4)) ORDER BY s.run_id, s.seg_id", workflow, rule,
                new NpgsqlParameter { Value = days.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Date }, ct,
                new NpgsqlParameter { Value = batch, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Char });

    /// <summary>The workflow's segments of these runs.</summary>
    public static Task<List<StoredSegment>> OfRunsAsync(NpgsqlConnection conn, string workflow, string? rule, IReadOnlyCollection<string> runIds, CancellationToken ct) =>
        runIds.Count == 0 ? Task.FromResult(new List<StoredSegment>())
            : ReadAsync(conn, Select + " AND s.run_id = ANY($2) ORDER BY s.run_id, s.seg_id", workflow, rule,
                new NpgsqlParameter { Value = runIds.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Char }, ct);

    private static async Task<List<StoredSegment>> ReadAsync(
        NpgsqlConnection conn, string sql, string workflow, string? rule, NpgsqlParameter second, CancellationToken ct, NpgsqlParameter? fourth = null)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.Add(new NpgsqlParameter { Value = workflow, NpgsqlDbType = NpgsqlDbType.Varchar });
        cmd.Parameters.Add(second);
        cmd.Parameters.Add(new NpgsqlParameter { Value = (object?)rule ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
        if (fourth is not null) cmd.Parameters.Add(fourth);
        var list = new List<StoredSegment>();
        await using NpgsqlDataReader r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            string[] attrs = r.GetFieldValue<string[]>(11);
            byte[] data = r.GetFieldValue<byte[]>(13);
            list.Add(new StoredSegment(
                r.GetInt64(0), r.GetFieldValue<DateOnly>(1), r.GetString(2).TrimEnd(), r.GetInt32(3), r.GetString(4), r.GetString(5),
                r.GetString(6), r.IsDBNull(7) ? null : r.GetInt64(7), r.GetString(8), r.GetInt64(9),
                r.GetFieldValue<DateTimeOffset>(10), r.GetString(14), r.GetString(15), r.GetString(16), r.GetString(17),
                r.GetFieldValue<DateTimeOffset>(18), SegmentData.Decode(data, attrs), r.GetString(19)));
        }
        return list;
    }
}

/// <summary>Reads replaced versions from <c>row_history</c>.</summary>
internal static class HistorySegments
{
    /// <summary>The match rows a run replaced, as segments (only the fields totals need are set).</summary>
    public static async Task<List<StoredSegment>> ReplacedByAsync(NpgsqlConnection conn, string workflow, string runId, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("""
            SELECT h.seg_id, h.event_day, h.run_id, h.source_key, h.attrs, h.raw_length, h.data,
                   so.terminal, so.archive, so.inner_archive, so.file, h.replaced_at
            FROM row_history h JOIN sources so ON so.source_key = h.source_key
            WHERE h.workflow = $1 AND h.replaced_by = $2 AND h.rule = ''
            ORDER BY h.seg_id
            """, conn);
        cmd.Parameters.Add(new NpgsqlParameter { Value = workflow, NpgsqlDbType = NpgsqlDbType.Varchar });
        cmd.Parameters.Add(new NpgsqlParameter { Value = runId, NpgsqlDbType = NpgsqlDbType.Char });
        var list = new List<StoredSegment>();
        await using NpgsqlDataReader r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            string[] attrs = r.GetFieldValue<string[]>(4);
            list.Add(new StoredSegment(
                r.GetInt64(0), r.GetFieldValue<DateOnly>(1), r.GetString(2).TrimEnd(), r.GetInt32(3), "", "", "", null, "", 0,
                r.GetFieldValue<DateTimeOffset>(11), r.GetString(7), r.GetString(8), r.GetString(9), r.GetString(10),
                r.GetFieldValue<DateTimeOffset>(11), SegmentData.Decode(r.GetFieldValue<byte[]>(6), attrs)));
        }
        return list;
    }
}
