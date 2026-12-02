// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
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

    /// <summary>The standard columns of a detail row (fbmcp-w's ReportColumns.Standard); every other column is an attribute.</summary>
    private static readonly HashSet<string> Standard = new(
        [.. RunColumns, "terminal", "archive", "file", "line", "raw",
         "event_ts", "event_date", "event_time", "inner_archive"],
        StringComparer.Ordinal);

    private static readonly HashSet<string> SummaryKnown = new([.. RunColumns, "matched", "first_ts", "last_ts"], StringComparer.Ordinal);

    private static readonly JsonWriterOptions AttrsWriterOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Indented = false,
        SkipValidation = true,
    };

    /// <summary>/ingest/rows, read with JsonElement so no JsonNode tree is built.</summary>
    public async Task<IngestResult> IngestRowsAsync(string agentId, JsonElement body, CancellationToken ct)
    {
        if (ParseElementBatch(body, agentId) is not { } batch)
        {
            return InvalidElement(body, agentId);
        }
        DateTimeOffset now = time.GetUtcNow();
        int count = batch.Rows.Count;
        var parsedRows = new ReportRow?[count];

        void ProcessRange(int start, int end)
        {
            var attrsScratch = new ArrayBufferWriter<byte>(1024);
            for (int i = start; i < end; i++)
            {
                parsedRows[i] = ToRowFromElement(batch.Rows[i], batch, now, attrsScratch);
            }
        }

        if (count >= 64)
        {
            Parallel.ForEach(Partitioner.Create(0, count), new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount },
                range => ProcessRange(range.Item1, range.Item2));
        }
        else
        {
            ProcessRange(0, count);
        }

        return await CommitRowsAsync(batch.RunId, batch.Request, batch.Workflow, batch.Revision, batch.ConfigHash, batch.CycleId, agentId, now, parsedRows, ct);
    }

    private async Task<IngestResult> CommitRowsAsync(
        string runId, long request, string workflow, long? revision, string configHash, string cycleId,
        string agentId, DateTimeOffset now, ReportRow?[] parsedRows, CancellationToken ct)
    {
        int count = parsedRows.Length;
        var rows = new List<ReportRow>(count);
        for (int i = 0; i < count; i++)
        {
            if (parsedRows[i] is not { } item)
            {
                return new IngestResult(IngestOutcome.Invalid, Error: "a row is missing a standard column");
            }
            rows.Add(item);
        }

        // Check run ownership outside the COPY transaction so concurrent HTTP batches for the same run can COPY in parallel.
        if (!await EnsureRunOwnedAsync(runId, workflow, revision, configHash, cycleId, agentId, now, ct))
        {
            return new IngestResult(IngestOutcome.Forbidden, Error: "the run belongs to another agent");
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await ClaimRequestAsync(runId, request, IngestKinds.Rows, rows.Count, now, ct))
        {
            return new IngestResult(IngestOutcome.Duplicate);
        }

        await CopyRowsAsync(rows, ct);

        await RunStore.RecordIngestAsync(db, runId, rows.Count, revision, configHash, cycleId, ct);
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

    private async Task<bool> EnsureRunOwnedAsync(
        string runId, string workflow, long? revision, string configHash, string cycleId, string agentId, DateTimeOffset now, CancellationToken ct)
    {
        string owner = await RunStore.EnsureExistsAsync(db, new Run
        {
            RunId = runId,
            Origin = cycleId.Length > 0 ? RunOrigins.Cycle : RunOrigins.Local,
            CycleId = cycleId.Length > 0 ? cycleId : null,
            AgentId = agentId,
            WorkflowId = workflow,
            Revision = revision,
            ConfigHash = configHash,
            Status = RunStatus.Unknown,
            CreatedAt = now,
        }, ct);
        return owner == agentId;
    }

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
    private Task<bool> ClaimRequestAsync(Batch b, string kind, int count, DateTimeOffset now, CancellationToken ct) =>
        ClaimRequestAsync(b.RunId, b.Request, kind, count, now, ct);

    private async Task<bool> ClaimRequestAsync(string runId, long request, string kind, int count, DateTimeOffset now, CancellationToken ct) =>
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO ingest_requests (run_id, kind, request, row_count, received_at)
            VALUES ({runId}, {kind}, {request}, {count}, {now})
            ON CONFLICT DO NOTHING
            """, ct) == 1;

    private sealed record ElementBatch(long Request, string RunId, List<JsonElement> Rows, string Workflow, long? Revision, string ConfigHash, string CycleId);

    private static ElementBatch? ParseElementBatch(JsonElement body, string agentId)
    {
        if (body.ValueKind != JsonValueKind.Object) return null;
        if (!body.TryGetProperty("request", out JsonElement reqEl) || ElementLong(reqEl) is not { } request) return null;
        if (!body.TryGetProperty("rows", out JsonElement arrEl) || arrEl.ValueKind != JsonValueKind.Array) return null;
        int len = arrEl.GetArrayLength();
        if (len == 0) return null;
        var rows = new List<JsonElement>(len);
        string? runId = null;
        foreach (JsonElement item in arrEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) return null;
            string? rId = PropString(item, "run_id");
            if (runId is null)
            {
                if (!Ids.IsUlid(rId)) return null;
                runId = rId;
            }
            else if (rId != runId)
            {
                return null;
            }
            if (PropString(item, "instance") != agentId) return null;
            rows.Add(item);
        }
        JsonElement first = rows[0];
        return new ElementBatch(request, runId!, rows, PropString(first, "workflow") ?? "", PropLong(first, "workflow_revision"),
            PropString(first, "config_hash") ?? "", PropString(first, "cycle_id") ?? "");
    }

    private static IngestResult InvalidElement(JsonElement body, string agentId)
    {
        if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("rows", out JsonElement arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in arr.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object && PropString(item, "instance") is { } inst && inst != agentId)
                {
                    return new IngestResult(IngestOutcome.Forbidden, Error: "a row's instance is not this agent");
                }
            }
        }
        return new IngestResult(IngestOutcome.Invalid, Error: "the body must be {\"request\": n, \"rows\": [...]} with rows of one run of this agent");
    }

    private static ReportRow? ToRowFromElement(JsonElement r, ElementBatch b, DateTimeOffset now, ArrayBufferWriter<byte> attrsScratch)
    {
        string? raw = null;
        long? line = null;
        string? file = null;
        string? inner = null;
        string? terminal = null;
        string? eventDate = null;
        string? eventTime = null;
        long? eventTs = null;
        string? instance = null;
        string? cycleId = null;
        string? backupDir = null;
        string? workflow = null;
        long? workflowRevision = null;
        string? configHash = null;
        string? archive = null;

        bool hasAttrs = false;
        attrsScratch.ResetWrittenCount();
        using (var aw = new Utf8JsonWriter(attrsScratch, AttrsWriterOptions))
        {
            aw.WriteStartObject();
            foreach (JsonProperty p in r.EnumerateObject())
            {
                switch (p.Name)
                {
                    case "raw": raw = ElementString(p.Value); break;
                    case "line": line = ElementLong(p.Value); break;
                    case "file": file = ElementString(p.Value); break;
                    case "inner_archive": inner = ElementString(p.Value); break;
                    case "terminal": terminal = ElementString(p.Value); break;
                    case "event_date": eventDate = ElementString(p.Value); break;
                    case "event_time": eventTime = ElementString(p.Value); break;
                    case "event_ts": eventTs = ElementLong(p.Value); break;
                    case "instance": instance = ElementString(p.Value); break;
                    case "cycle_id": cycleId = ElementString(p.Value); break;
                    case "backup_dir": backupDir = ElementString(p.Value); break;
                    case "workflow": workflow = ElementString(p.Value); break;
                    case "workflow_revision": workflowRevision = ElementLong(p.Value); break;
                    case "config_hash": configHash = ElementString(p.Value); break;
                    case "archive": archive = ElementString(p.Value); break;
                    case "run_id": break;
                    default:
                        hasAttrs = true;
                        aw.WritePropertyName(p.Name);
                        p.Value.WriteTo(aw);
                        break;
                }
            }
            aw.WriteEndObject();
        }

        if (raw is null || line is null)
        {
            return null;
        }

        return new ReportRow
        {
            ReceivedAt = now,
            RunId = b.RunId,
            Request = b.Request,
            Instance = instance ?? "",
            CycleId = cycleId ?? "",
            BackupDir = backupDir ?? "",
            Workflow = workflow ?? "",
            WorkflowRevision = workflowRevision,
            ConfigHash = configHash ?? "",
            Terminal = terminal ?? "",
            Archive = archive ?? "",
            File = file ?? "",
            Line = line.Value,
            Raw = raw,
            InnerArchive = inner ?? "",
            EventTs = eventTs,
            EventDate = eventDate,
            EventTime = eventTime,
            Attrs = hasAttrs ? Encoding.UTF8.GetString(attrsScratch.WrittenSpan) : "{}",
        };
    }

    private static string? PropString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out JsonElement el) ? ElementString(el) : null;

    private static long? PropLong(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out JsonElement el) ? ElementLong(el) : null;

    private static string? ElementString(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.String => el.GetString(),
        _ => el.GetRawText(),
    };

    private static long? ElementLong(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.Number when el.TryGetInt64(out long v) => v,
        JsonValueKind.String when long.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long v) => v,
        _ => null,
    };

    /// <summary>Bulk insert with PostgreSQL COPY, inside the request's transaction.</summary>
    private async Task CopyRowsAsync(List<ReportRow> rows, CancellationToken ct)
    {
        var conn = (NpgsqlConnection)db.Database.GetDbConnection();
        await using NpgsqlBinaryImporter w = await conn.BeginBinaryImportAsync("""
            COPY report_rows (received_at, run_id, request, instance, cycle_id, backup_dir, workflow, workflow_revision,
                config_hash, terminal, archive, file, line, raw, inner_archive, event_ts, event_date, event_time,
                attrs) FROM STDIN (FORMAT BINARY)
            """, ct);
        foreach (ReportRow r in rows)
        {
            // Synchronous Write buffers into Npgsql's internal write buffer without per-column async overhead.
            w.StartRow();
            w.Write(r.ReceivedAt, NpgsqlDbType.TimestampTz);
            w.Write(r.RunId, NpgsqlDbType.Char);
            w.Write(r.Request, NpgsqlDbType.Bigint);
            w.Write(r.Instance, NpgsqlDbType.Varchar);
            w.Write(r.CycleId, NpgsqlDbType.Varchar);
            w.Write(r.BackupDir, NpgsqlDbType.Text);
            w.Write(r.Workflow, NpgsqlDbType.Varchar);
            WriteNullableSync(w, r.WorkflowRevision, NpgsqlDbType.Bigint);
            w.Write(r.ConfigHash, NpgsqlDbType.Varchar);
            w.Write(r.Terminal, NpgsqlDbType.Varchar);
            w.Write(r.Archive, NpgsqlDbType.Text);
            w.Write(r.File, NpgsqlDbType.Text);
            w.Write(r.Line, NpgsqlDbType.Bigint);
            w.Write(r.Raw, NpgsqlDbType.Text);
            w.Write(r.InnerArchive, NpgsqlDbType.Text);
            WriteNullableSync(w, r.EventTs, NpgsqlDbType.Bigint);
            WriteNullableSync(w, r.EventDate, NpgsqlDbType.Varchar);
            WriteNullableSync(w, r.EventTime, NpgsqlDbType.Varchar);
            w.Write(r.Attrs, NpgsqlDbType.Jsonb);
        }
        await w.CompleteAsync(ct);
    }

    private static void WriteNullableSync<T>(NpgsqlBinaryImporter w, T? value, NpgsqlDbType type)
    {
        if (value is null)
        {
            w.WriteNull();
        }
        else
        {
            w.Write(value, type);
        }
    }
}
