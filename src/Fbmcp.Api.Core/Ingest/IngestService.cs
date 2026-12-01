// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fbmcp.Api.Core.Hashing;
using Fbmcp.Api.Core.Runs;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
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
internal sealed class IngestService(FbmcpDbContext db, TimeProvider time, IOptions<IngestOptions>? ingestOptions = null)
{
    private readonly bool _verifyHashOnIngest = ingestOptions?.Value.VerifyHashOnIngest ?? true;
    /// <summary>The run columns on every detail and summary row (fbmcp-w's ReportColumns.Run).</summary>
    private static readonly string[] RunColumns = ["instance", "cycle_id", "backup_dir", "workflow", "workflow_revision", "config_hash", "run_id"];

    /// <summary>The standard columns of a detail row (fbmcp-w's ReportColumns.Standard plus docs/plan.md 1.3).</summary>
    private static readonly HashSet<string> Standard = new(
        [.. RunColumns, "terminal", "archive", "file", "line", "raw",
         "event_ts", "event_date", "event_time", "event_attrs", "inner_archive", "row_hash", "row_simhash", "hash_version"],
        StringComparer.Ordinal);

    private static readonly HashSet<string> SummaryKnown = new([.. RunColumns, "matched", "first_ts", "last_ts"], StringComparer.Ordinal);

    private static readonly JsonWriterOptions FieldsWriterOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Indented = false,
        SkipValidation = true,
    };

    /// <summary>Zero-JsonNode fast path for /ingest/rows using JsonElement.</summary>
    public async Task<IngestResult> IngestRowsAsync(string agentId, JsonElement body, CancellationToken ct)
    {
        if (ParseElementBatch(body, agentId) is not { } batch)
        {
            return InvalidElement(body, agentId);
        }
        DateTimeOffset now = time.GetUtcNow();
        int count = batch.Rows.Count;
        var parsedRows = new (ReportRow Row, byte[] TextId, string Text)?[count];

        bool verifyHash = _verifyHashOnIngest;
        void ProcessRange(int start, int end)
        {
            var hashScratch = new ArrayBufferWriter<byte>(2048);
            var fieldsScratch = new ArrayBufferWriter<byte>(1024);
            var maskCache = new Dictionary<string, string>(64, StringComparer.Ordinal);
            var textCache = new Dictionary<(string Attrs, string File, string MaskedRaw, string Terminal), (byte[] Id, string Text)>(64);
            for (int i = start; i < end; i++)
            {
                parsedRows[i] = ToRowFromElement(batch.Rows[i], batch, now, verifyHash, hashScratch, fieldsScratch, maskCache, textCache);
            }
        }

        if (count >= 64)
        {
            Parallel.ForEach(Partitioner.Create(0, count), new ParallelOptions { MaxDegreeOfParallelism = 4 }, range => ProcessRange(range.Item1, range.Item2));
        }
        else
        {
            ProcessRange(0, count);
        }

        return await CommitRowsAsync(batch.RunId, batch.Request, batch.Workflow, batch.Revision, batch.ConfigHash, batch.CycleId, agentId, now, parsedRows, ct);
    }

    public async Task<IngestResult> IngestRowsAsync(string agentId, JsonObject body, CancellationToken ct)
    {
        if (Parse(body, agentId) is not { } batch)
        {
            return Invalid(body, agentId);
        }
        DateTimeOffset now = time.GetUtcNow();
        int count = batch.Rows.Count;
        var parsedRows = new (ReportRow Row, byte[] TextId, string Text)?[count];
        if (count >= 64)
        {
            // Parse, verify row_hash and mask embedding texts across cores before opening the DB transaction.
            Parallel.For(0, count, i =>
            {
                if (ToRow(batch.Rows[i], batch, now) is { } parsed)
                {
                    string text = RowHashes.EmbeddingText(parsed.Event);
                    byte[] id = SHA256.HashData(Encoding.UTF8.GetBytes(text));
                    parsed.Row.EmbeddingTextId = id;
                    parsedRows[i] = (parsed.Row, id, text);
                }
            });
        }
        else
        {
            for (int i = 0; i < count; i++)
            {
                if (ToRow(batch.Rows[i], batch, now) is { } parsed)
                {
                    string text = RowHashes.EmbeddingText(parsed.Event);
                    byte[] id = SHA256.HashData(Encoding.UTF8.GetBytes(text));
                    parsed.Row.EmbeddingTextId = id;
                    parsedRows[i] = (parsed.Row, id, text);
                }
            }
        }

        return await CommitRowsAsync(batch.RunId, batch.Request, batch.Workflow, batch.Revision, batch.ConfigHash, batch.CycleId, agentId, now, parsedRows, ct);
    }

    private async Task<IngestResult> CommitRowsAsync(
        string runId, long request, string workflow, long? revision, string configHash, string cycleId,
        string agentId, DateTimeOffset now, (ReportRow Row, byte[] TextId, string Text)?[] parsedRows, CancellationToken ct)
    {
        int count = parsedRows.Length;
        var rows = new List<ReportRow>(count);
        var texts = new Dictionary<string, (byte[] Id, string Text, long Count)>(StringComparer.Ordinal);
        int mismatches = 0;
        for (int i = 0; i < count; i++)
        {
            if (parsedRows[i] is not { } item)
            {
                return new IngestResult(IngestOutcome.Invalid, Error: "a row is missing a standard column or has a bad row_hash");
            }
            if (item.Row.HashOk == false)
            {
                mismatches++;
            }
            string key = Convert.ToHexString(item.TextId);
            texts[key] = texts.TryGetValue(key, out var t) ? t with { Count = t.Count + 1 } : (item.TextId, item.Text, 1);
            rows.Add(item.Row);
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Check run ownership without FOR UPDATE so concurrent HTTP batches for the same run can COPY in parallel.
        if (!await EnsureRunOwnedAsync(runId, workflow, revision, configHash, cycleId, agentId, now, ct))
        {
            return new IngestResult(IngestOutcome.Forbidden, Error: "the run belongs to another agent");
        }
        if (!await ClaimRequestAsync(runId, request, IngestKinds.Rows, rows.Count, now, ct))
        {
            return new IngestResult(IngestOutcome.Duplicate);
        }

        // Deterministic key order avoids deadlocks between concurrent batches with overlapping texts.
        var ordered = texts.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => kv.Value).ToList();
        byte[][] ids = ordered.Select(t => t.Id).ToArray();
        string[] bodies = ordered.Select(t => t.Text).ToArray();
        long[] counts = ordered.Select(t => t.Count).ToArray();
        await EnsureTextsAsync(ids, bodies, now, ct);

        await CopyRowsAsync(rows, ct);

        // The counts of shared rows come last: their locks are held until commit, and most batches share texts.
        await AddTextCountsAsync(ids, counts, ct);
        await RunStore.RecordIngestAsync(db, runId, rows.Count, mismatches, revision, configHash, cycleId, ct);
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

    /// <summary>
    /// Stores the texts that are new, with no rows yet, and keeps all of them from being deleted until commit.
    /// Existing texts get a key share lock only, so batches with the same texts do not wait for each other.
    /// </summary>
    private async Task EnsureTextsAsync(byte[][] ids, string[] bodies, DateTimeOffset now, CancellationToken ct)
    {
        List<int> locked;
        do
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO embedding_texts (id, text, row_count, created_at)
                SELECT i, t, 0, {now} FROM unnest({ids}::bytea[], {bodies}::text[]) AS x(i, t)
                ON CONFLICT (id) DO NOTHING
                """, ct);
            locked = await db.Database.SqlQuery<int>($"""
                WITH held AS (SELECT id FROM embedding_texts WHERE id = ANY({ids}) ORDER BY id FOR KEY SHARE)
                SELECT count(*)::int AS "Value" FROM held
                """).ToListAsync(ct);
        }
        // Retention can delete an unused text between the two statements; then it is inserted again.
        while (locked[0] < ids.Length);
    }

    private async Task AddTextCountsAsync(byte[][] ids, long[] counts, CancellationToken ct)
    {
        // An UPDATE picks its own row order, so the rows are locked in key order first to avoid deadlocks.
        await db.Database.ExecuteSqlAsync($"""
            SELECT 1 FROM embedding_texts WHERE id = ANY({ids}) ORDER BY id FOR NO KEY UPDATE
            """, ct);
        await db.Database.ExecuteSqlAsync($"""
            UPDATE embedding_texts t SET row_count = t.row_count + x.c
            FROM unnest({ids}::bytea[], {counts}::bigint[]) AS x(i, c)
            WHERE t.id = x.i
            """, ct);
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

    private static (ReportRow Row, byte[] TextId, string Text)? ToRowFromElement(
        JsonElement r, ElementBatch b, DateTimeOffset now, bool verifyHash,
        ArrayBufferWriter<byte> hashScratch, ArrayBufferWriter<byte> fieldsScratch,
        Dictionary<string, string> maskCache,
        Dictionary<(string Attrs, string File, string MaskedRaw, string Terminal), (byte[] Id, string Text)> textCache)
    {
        string? raw = PropString(r, "raw");
        long? line = PropLong(r, "line");
        byte[]? hash = RowHashes.ParseHash(PropString(r, "row_hash"));
        long? simhash = PropLong(r, "row_simhash");
        long? version = PropLong(r, "hash_version");
        if (raw is null || line is null || hash is null || simhash is null || version is null or < 0 or > short.MaxValue)
        {
            return null;
        }

        string? attrsStr = PropString(r, "event_attrs");
        string attrsKey = string.IsNullOrEmpty(attrsStr) ? "{}" : attrsStr;
        string file = PropString(r, "file") ?? "";
        string inner = PropString(r, "inner_archive") ?? "";
        string terminal = PropString(r, "terminal") ?? "";
        string? eventDate = PropString(r, "event_date");
        string? eventTime = PropString(r, "event_time");
        long? eventTs = PropLong(r, "event_ts");

        string maskedRaw = Masker.MaskCached(raw, maskCache);
        var cacheKey = (attrsKey, file, maskedRaw, terminal);
        bool textHit = textCache.TryGetValue(cacheKey, out (byte[] Id, string Text) cachedText);

        // Only parse event_attrs JSON when needed (sync hash verification, or first time seeing this template).
        JsonDocument? attrsDoc = null;
        JsonElement attrsEl = default;
        string attrsJson = attrsKey;
        if (verifyHash || !textHit)
        {
            try
            {
                if (!string.IsNullOrEmpty(attrsStr))
                {
                    attrsDoc = JsonDocument.Parse(attrsStr);
                    attrsEl = attrsDoc.RootElement.ValueKind == JsonValueKind.Object ? attrsDoc.RootElement : default;
                    attrsJson = attrsEl.ValueKind == JsonValueKind.Object ? attrsStr : "{}";
                }
                else
                {
                    attrsJson = "{}";
                }
            }
            catch (JsonException)
            {
                attrsDoc?.Dispose();
                return null;
            }
        }

        try
        {
            fieldsScratch.ResetWrittenCount();
            using (var fw = new Utf8JsonWriter(fieldsScratch, FieldsWriterOptions))
            {
                fw.WriteStartObject();
                foreach (JsonProperty p in r.EnumerateObject())
                {
                    if (!Standard.Contains(p.Name))
                    {
                        fw.WritePropertyName(p.Name);
                        p.Value.WriteTo(fw);
                    }
                }
                fw.WriteEndObject();
            }
            string fieldsJson = Encoding.UTF8.GetString(fieldsScratch.WrittenSpan);

            JsonElement hashAttrs = attrsEl.ValueKind == JsonValueKind.Object ? attrsEl : EmptyObject;
            bool? ok = verifyHash && version == RowHashes.Version
                ? RowHashes.RowHashBytes(hashAttrs, eventDate, file, inner, line.Value, raw, terminal, eventTime, eventTs, hashScratch).AsSpan().SequenceEqual(hash)
                : null;

            byte[] textId;
            string text;
            if (textHit)
            {
                textId = cachedText.Id;
                text = cachedText.Text;
            }
            else
            {
                text = RowHashes.EmbeddingText(hashAttrs, file, raw, terminal, maskCache);
                textId = SHA256.HashData(Encoding.UTF8.GetBytes(text));
                if (textCache.Count < 512)
                {
                    textCache[cacheKey] = (textId, text);
                }
            }

            var row = new ReportRow
            {
                ReceivedAt = now,
                RunId = b.RunId,
                Request = b.Request,
                Instance = PropString(r, "instance") ?? "",
                CycleId = PropString(r, "cycle_id") ?? "",
                BackupDir = PropString(r, "backup_dir") ?? "",
                Workflow = PropString(r, "workflow") ?? "",
                WorkflowRevision = PropLong(r, "workflow_revision"),
                ConfigHash = PropString(r, "config_hash") ?? "",
                Terminal = terminal,
                Archive = PropString(r, "archive") ?? "",
                File = file,
                Line = line.Value,
                Raw = raw,
                InnerArchive = inner,
                EventTs = eventTs,
                EventDate = eventDate,
                EventTime = eventTime,
                Attrs = attrsJson,
                Fields = fieldsJson,
                RowHash = hash,
                RowSimhash = simhash.Value,
                HashVersion = (short)version.Value,
                HashOk = ok,
                EmbeddingTextId = textId,
            };
            return (row, textId, text);
        }
        finally
        {
            attrsDoc?.Dispose();
        }
    }

    private static readonly JsonElement EmptyObject = JsonDocument.Parse("{}").RootElement;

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
            w.Write(r.Fields, NpgsqlDbType.Jsonb);
            w.Write(r.RowHash, NpgsqlDbType.Bytea);
            w.Write(r.RowSimhash, NpgsqlDbType.Bigint);
            w.Write(r.HashVersion, NpgsqlDbType.Smallint);
            WriteNullableSync(w, r.HashOk, NpgsqlDbType.Boolean);
            WriteNullableSync(w, r.EmbeddingTextId, NpgsqlDbType.Bytea);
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
