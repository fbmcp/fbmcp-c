// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fbmcp.Api.Core.Hashing;
using Fbmcp.Api.Core.Runs;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace Fbmcp.Api.Core.Ingest;

internal enum IngestOutcome
{
    Stored,

    /// <summary>The request was stored before (an fbmdr retry); nothing changed.</summary>
    Duplicate,

    Invalid,
    Forbidden,
}

internal sealed record IngestResult(IngestOutcome Outcome, int Rows = 0, string? Error = null);

/// <summary>
/// Rows and summaries sent by fbmdr's http reporter (Q14, docs/plan.md 5.8). One request holds the
/// rows of one run; it is stored whole or not at all, and a repeated request changes nothing.
/// </summary>
internal sealed class IngestService(FbmcpDbContext db, TimeProvider time)
{
    /// <summary>The run columns on every detail and summary row (fbmcp-w's ReportColumns.Run).</summary>
    private static readonly string[] RunColumns = ["instance", "cycle_id", "backup_dir", "workflow", "workflow_revision", "config_hash", "run_id"];

    /// <summary>The standard columns of a detail row (fbmcp-w's ReportColumns.Standard plus docs/plan.md 1.3).</summary>
    private static readonly HashSet<string> Standard = new(
        [.. RunColumns, "terminal", "archive", "file", "line", "raw",
         "event_ts", "event_date", "event_time", "event_attrs", "inner_archive", "row_hash", "row_simhash", "hash_version"],
        StringComparer.Ordinal);

    private static readonly HashSet<string> SummaryKnown = new([.. RunColumns, "matched", "first_ts", "last_ts"], StringComparer.Ordinal);

    public async Task<IngestResult> IngestRowsAsync(string agentId, JsonObject body, CancellationToken ct)
    {
        if (Parse(body, agentId) is not { } batch)
        {
            return Invalid(body, agentId);
        }
        DateTimeOffset now = time.GetUtcNow();
        var rows = new List<ReportRow>(batch.Rows.Count);
        var texts = new Dictionary<string, (byte[] Id, string Text, long Count)>(StringComparer.Ordinal);
        int mismatches = 0;
        foreach (JsonObject r in batch.Rows)
        {
            if (ToRow(r, batch, now) is not { } parsed)
            {
                return new IngestResult(IngestOutcome.Invalid, Error: "a row is missing a standard column or has a bad row_hash");
            }
            (ReportRow row, RowEvent e) = parsed;
            if (row.HashOk == false)
            {
                mismatches++;
            }
            string text = RowHashes.EmbeddingText(e);
            byte[] id = SHA256.HashData(Encoding.UTF8.GetBytes(text));
            row.EmbeddingTextId = id;
            string key = Convert.ToHexString(id);
            texts[key] = texts.TryGetValue(key, out var t) ? t with { Count = t.Count + 1 } : (id, text, 1);
            rows.Add(row);
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (await EnsureRunAsync(batch, agentId, now, ct) is not { } run)
        {
            return new IngestResult(IngestOutcome.Forbidden, Error: "the run belongs to another agent");
        }
        if (!await ClaimRequestAsync(batch, IngestKinds.Rows, rows.Count, now, ct))
        {
            return new IngestResult(IngestOutcome.Duplicate);
        }

        byte[][] ids = texts.Values.Select(t => t.Id).ToArray();
        string[] bodies = texts.Values.Select(t => t.Text).ToArray();
        long[] counts = texts.Values.Select(t => t.Count).ToArray();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO embedding_texts (id, text, row_count, created_at)
            SELECT i, t, c, {now} FROM unnest({ids}::bytea[], {bodies}::text[], {counts}::bigint[]) AS x(i, t, c)
            ON CONFLICT (id) DO UPDATE SET row_count = embedding_texts.row_count + EXCLUDED.row_count
            """, ct);

        await CopyRowsAsync(rows, ct);

        run.RowCount += rows.Count;
        run.HashMismatchCount += mismatches;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new IngestResult(IngestOutcome.Stored, rows.Count);
    }

    public async Task<IngestResult> IngestSummariesAsync(string agentId, JsonObject body, CancellationToken ct)
    {
        if (Parse(body, agentId) is not { } batch)
        {
            return Invalid(body, agentId);
        }
        DateTimeOffset now = time.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (await EnsureRunAsync(batch, agentId, now, ct) is null)
        {
            return new IngestResult(IngestOutcome.Forbidden, Error: "the run belongs to another agent");
        }
        if (!await ClaimRequestAsync(batch, IngestKinds.Summaries, batch.Rows.Count, now, ct))
        {
            return new IngestResult(IngestOutcome.Duplicate);
        }
        foreach (JsonObject r in batch.Rows)
        {
            var group = new JsonObject();
            foreach (KeyValuePair<string, JsonNode?> p in r.Where(p => !SummaryKnown.Contains(p.Key)))
            {
                group[p.Key] = JsonValues.String(p.Value);
            }
            RunSummary s = RunStore.Summary(
                batch.RunId, group, JsonValues.Long(r["matched"]) ?? 0, JsonValues.Time(r["first_ts"]), JsonValues.Time(r["last_ts"]),
                JsonValues.String(r["workflow"]) ?? "", JsonValues.Long(r["workflow_revision"]), JsonValues.String(r["config_hash"]) ?? "",
                agentId, JsonValues.String(r["cycle_id"]) ?? "", SummarySources.Reporter, now);
            await RunStore.UpsertSummaryAsync(db, s, ct);
        }
        await tx.CommitAsync(ct);
        return new IngestResult(IngestOutcome.Stored, batch.Rows.Count);
    }

    private sealed record Batch(long Request, string RunId, IReadOnlyList<JsonObject> Rows, string Workflow, long? Revision, string ConfigHash, string CycleId);

    /// <summary>The request number and rows; null when the body is not a valid batch of one run of this agent.</summary>
    private static Batch? Parse(JsonObject body, string agentId)
    {
        if (JsonValues.Long(body["request"]) is not { } request || body["rows"] is not JsonArray array || array.Count == 0)
        {
            return null;
        }
        List<JsonObject> rows = array.OfType<JsonObject>().ToList();
        if (rows.Count != array.Count)
        {
            return null;
        }
        string? runId = JsonValues.String(rows[0]["run_id"]);
        if (!Ids.IsUlid(runId) || rows.Any(r => JsonValues.String(r["run_id"]) != runId))
        {
            return null;
        }
        if (rows.Any(r => JsonValues.String(r["instance"]) != agentId))
        {
            return null;
        }
        JsonObject first = rows[0];
        return new Batch(request, runId!, rows, JsonValues.String(first["workflow"]) ?? "", JsonValues.Long(first["workflow_revision"]),
            JsonValues.String(first["config_hash"]) ?? "", JsonValues.String(first["cycle_id"]) ?? "");
    }

    /// <summary>Tells a row of another agent (403) from a malformed body (400).</summary>
    private static IngestResult Invalid(JsonObject body, string agentId) =>
        body["rows"] is JsonArray rows && rows.OfType<JsonObject>().Any(r => JsonValues.String(r["instance"]) is { } i && i != agentId)
            ? new IngestResult(IngestOutcome.Forbidden, Error: "a row's instance is not this agent")
            : new IngestResult(IngestOutcome.Invalid, Error: "the body must be {\"request\": n, \"rows\": [...]} with rows of one run of this agent");

    private async Task<Run?> EnsureRunAsync(Batch b, string agentId, DateTimeOffset now, CancellationToken ct)
    {
        Run run = await RunStore.EnsureLockedAsync(db, new Run
        {
            RunId = b.RunId,
            Origin = b.CycleId.Length > 0 ? RunOrigins.Cycle : RunOrigins.Local,
            CycleId = b.CycleId.Length > 0 ? b.CycleId : null,
            AgentId = agentId,
            WorkflowId = b.Workflow,
            Revision = b.Revision,
            ConfigHash = b.ConfigHash,
            Status = RunStatus.Unknown,
            CreatedAt = now,
        }, ct);
        if (run.AgentId != agentId)
        {
            return null;
        }
        run.Revision ??= b.Revision;
        run.ConfigHash ??= b.ConfigHash;
        if (run.CycleId is null && b.CycleId.Length > 0)
        {
            run.CycleId = b.CycleId;
        }
        return run;
    }

    /// <summary>Records the request; false when it was stored before.</summary>
    private async Task<bool> ClaimRequestAsync(Batch b, string kind, int count, DateTimeOffset now, CancellationToken ct) =>
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO ingest_requests (run_id, kind, request, row_count, received_at)
            VALUES ({b.RunId}, {kind}, {b.Request}, {count}, {now})
            ON CONFLICT DO NOTHING
            """, ct) == 1;

    private static (ReportRow Row, RowEvent Event)? ToRow(JsonObject r, Batch b, DateTimeOffset now)
    {
        string? raw = JsonValues.String(r["raw"]);
        long? line = JsonValues.Long(r["line"]);
        byte[]? hash = RowHashes.ParseHash(JsonValues.String(r["row_hash"]));
        long? simhash = JsonValues.Long(r["row_simhash"]);
        long? version = JsonValues.Long(r["hash_version"]);
        if (raw is null || line is null || hash is null || simhash is null || version is null or < 0 or > short.MaxValue)
        {
            return null;
        }
        JsonObject attrs;
        try
        {
            attrs = JsonValues.String(r["event_attrs"]) is { Length: > 0 } a ? JsonNode.Parse(a) as JsonObject ?? [] : [];
        }
        catch (JsonException)
        {
            return null;
        }
        var fields = new JsonObject();
        foreach (KeyValuePair<string, JsonNode?> p in r.Where(p => !Standard.Contains(p.Key)))
        {
            fields[p.Key] = p.Value?.DeepClone();
        }
        var e = new RowEvent(
            attrs, JsonValues.String(r["event_date"]), JsonValues.String(r["file"]) ?? "", JsonValues.String(r["inner_archive"]) ?? "",
            line.Value, raw, JsonValues.String(r["terminal"]) ?? "", JsonValues.String(r["event_time"]), JsonValues.Long(r["event_ts"]));
        bool? ok = version == RowHashes.Version ? RowHashes.ParseHash(RowHashes.RowHash(e))!.AsSpan().SequenceEqual(hash) : null;
        var row = new ReportRow
        {
            ReceivedAt = now,
            RunId = b.RunId,
            Request = b.Request,
            Instance = JsonValues.String(r["instance"]) ?? "",
            CycleId = JsonValues.String(r["cycle_id"]) ?? "",
            BackupDir = JsonValues.String(r["backup_dir"]) ?? "",
            Workflow = JsonValues.String(r["workflow"]) ?? "",
            WorkflowRevision = JsonValues.Long(r["workflow_revision"]),
            ConfigHash = JsonValues.String(r["config_hash"]) ?? "",
            Terminal = e.Terminal,
            Archive = JsonValues.String(r["archive"]) ?? "",
            File = e.File,
            Line = e.Line,
            Raw = raw,
            InnerArchive = e.Inner,
            EventTs = e.Ts,
            EventDate = e.Date,
            EventTime = e.Time,
            Attrs = attrs.ToJsonString(),
            Fields = fields.ToJsonString(),
            RowHash = hash,
            RowSimhash = simhash.Value,
            HashVersion = (short)version.Value,
            HashOk = ok,
        };
        return (row, e);
    }

    /// <summary>Bulk insert with PostgreSQL COPY, inside the request's transaction.</summary>
    private async Task CopyRowsAsync(List<ReportRow> rows, CancellationToken ct)
    {
        var conn = (NpgsqlConnection)db.Database.GetDbConnection();
        await using NpgsqlBinaryImporter w = await conn.BeginBinaryImportAsync("""
            COPY report_rows (received_at, run_id, request, instance, cycle_id, backup_dir, workflow, workflow_revision,
                config_hash, terminal, archive, file, line, raw, inner_archive, event_ts, event_date, event_time,
                attrs, fields, row_hash, row_simhash, hash_version, hash_ok, embedding_text_id) FROM STDIN (FORMAT BINARY)
            """, ct);
        foreach (ReportRow r in rows)
        {
            await w.StartRowAsync(ct);
            await w.WriteAsync(r.ReceivedAt, NpgsqlDbType.TimestampTz, ct);
            await w.WriteAsync(r.RunId, NpgsqlDbType.Char, ct);
            await w.WriteAsync(r.Request, NpgsqlDbType.Bigint, ct);
            await w.WriteAsync(r.Instance, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(r.CycleId, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(r.BackupDir, NpgsqlDbType.Text, ct);
            await w.WriteAsync(r.Workflow, NpgsqlDbType.Varchar, ct);
            await WriteNullable(w, r.WorkflowRevision, NpgsqlDbType.Bigint, ct);
            await w.WriteAsync(r.ConfigHash, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(r.Terminal, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(r.Archive, NpgsqlDbType.Text, ct);
            await w.WriteAsync(r.File, NpgsqlDbType.Text, ct);
            await w.WriteAsync(r.Line, NpgsqlDbType.Bigint, ct);
            await w.WriteAsync(r.Raw, NpgsqlDbType.Text, ct);
            await w.WriteAsync(r.InnerArchive, NpgsqlDbType.Text, ct);
            await WriteNullable(w, r.EventTs, NpgsqlDbType.Bigint, ct);
            await WriteNullable(w, r.EventDate, NpgsqlDbType.Varchar, ct);
            await WriteNullable(w, r.EventTime, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(r.Attrs, NpgsqlDbType.Jsonb, ct);
            await w.WriteAsync(r.Fields, NpgsqlDbType.Jsonb, ct);
            await w.WriteAsync(r.RowHash, NpgsqlDbType.Bytea, ct);
            await w.WriteAsync(r.RowSimhash, NpgsqlDbType.Bigint, ct);
            await w.WriteAsync(r.HashVersion, NpgsqlDbType.Smallint, ct);
            await WriteNullable(w, r.HashOk, NpgsqlDbType.Boolean, ct);
            await WriteNullable(w, r.EmbeddingTextId, NpgsqlDbType.Bytea, ct);
        }
        await w.CompleteAsync(ct);
    }

    private static async Task WriteNullable<T>(NpgsqlBinaryImporter w, T? value, NpgsqlDbType type, CancellationToken ct)
    {
        if (value is null)
        {
            await w.WriteNullAsync(ct);
        }
        else
        {
            await w.WriteAsync(value, type, ct);
        }
    }
}
