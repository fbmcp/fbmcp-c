// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Api.Data;
using Npgsql;
using NpgsqlTypes;

namespace Fbmcp.Api.Core.Dedupe;

/// <summary>
/// Writes a run's totals with COPY. A run over years has hundreds of thousands of them; as tracked entities they took more
/// memory than its rows.
/// </summary>
internal static class TotalsWriter
{
    public static async Task WriteAsync(NpgsqlConnection conn, List<RunMeasure> rows, CancellationToken ct)
    {
        if (rows.Count == 0) return;
        await using NpgsqlBinaryImporter w = await conn.BeginBinaryImportAsync("""
            COPY run_measures (run_id, day, dimension, value, measure, workflow, n, invalid, sum, min, max, sketch, received_at)
            FROM STDIN (FORMAT BINARY)
            """, ct);
        foreach (RunMeasure r in rows)
        {
            await w.StartRowAsync(ct);
            await w.WriteAsync(r.RunId, NpgsqlDbType.Char, ct);
            await w.WriteAsync(r.Day, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(r.Dimension, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(r.Value, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(r.Measure, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(r.Workflow, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(r.N, NpgsqlDbType.Bigint, ct);
            await w.WriteAsync(r.Invalid, NpgsqlDbType.Bigint, ct);
            await w.WriteAsync(r.Sum, NpgsqlDbType.Double, ct);
            await WriteOrNullAsync(w, r.Min, NpgsqlDbType.Double, ct);
            await WriteOrNullAsync(w, r.Max, NpgsqlDbType.Double, ct);
            if (r.Sketch is null) await w.WriteNullAsync(ct);
            else await w.WriteAsync(r.Sketch, NpgsqlDbType.Jsonb, ct);
            await w.WriteAsync(r.ReceivedAt, NpgsqlDbType.TimestampTz, ct);
        }
        await w.CompleteAsync(ct);
    }

    public static async Task WriteAsync(NpgsqlConnection conn, List<RunCategory> rows, CancellationToken ct)
    {
        if (rows.Count == 0) return;
        await using NpgsqlBinaryImporter w = await conn.BeginBinaryImportAsync("""
            COPY run_categories (run_id, name, value, day, workflow, workflow_revision, config_hash, instance, cycle_id, matched,
                first_ts, last_ts, source, received_at)
            FROM STDIN (FORMAT BINARY)
            """, ct);
        foreach (RunCategory r in rows)
        {
            await w.StartRowAsync(ct);
            await w.WriteAsync(r.RunId, NpgsqlDbType.Char, ct);
            await w.WriteAsync(r.Name, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(r.Value, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(r.Day, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(r.Workflow, NpgsqlDbType.Varchar, ct);
            await WriteOrNullAsync(w, r.WorkflowRevision, NpgsqlDbType.Bigint, ct);
            await w.WriteAsync(r.ConfigHash, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(r.Instance, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(r.CycleId, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(r.Matched, NpgsqlDbType.Bigint, ct);
            await WriteOrNullAsync(w, r.FirstTs, NpgsqlDbType.TimestampTz, ct);
            await WriteOrNullAsync(w, r.LastTs, NpgsqlDbType.TimestampTz, ct);
            await w.WriteAsync(r.Source, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(r.ReceivedAt, NpgsqlDbType.TimestampTz, ct);
        }
        await w.CompleteAsync(ct);
    }

    public static async Task WriteAsync(NpgsqlConnection conn, IEnumerable<RunSubjectDim> rows, CancellationToken ct)
    {
        await using NpgsqlBinaryImporter w = await conn.BeginBinaryImportAsync(
            "COPY run_subject_dims (run_id, workflow, subject, dimension, value, n, received_at) FROM STDIN (FORMAT BINARY)", ct);
        foreach (RunSubjectDim r in rows)
        {
            await w.StartRowAsync(ct);
            await w.WriteAsync(r.RunId, NpgsqlDbType.Char, ct);
            await w.WriteAsync(r.Workflow, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(r.Subject, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(r.Dimension, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(r.Value, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(r.N, NpgsqlDbType.Bigint, ct);
            await w.WriteAsync(r.ReceivedAt, NpgsqlDbType.TimestampTz, ct);
        }
        await w.CompleteAsync(ct);
    }

    private static Task WriteOrNullAsync<T>(NpgsqlBinaryImporter w, T? value, NpgsqlDbType type, CancellationToken ct) where T : struct =>
        value is { } v ? w.WriteAsync(v, type, ct) : w.WriteNullAsync(ct);
}
