// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Fbmcp.Api.Core;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Fbmcp.Api.IntegrationTests;

public class RunsAndIngestTests(ApiFactory api) : IClassFixture<ApiFactory>
{
    private static string NewRun() => Ids.NewUlid(DateTimeOffset.UtcNow);

    private async Task<(HttpClient Agent, string WorkId)> ClaimedWork(string agent, string workflow)
    {
        HttpClient a = await api.AgentClient(agent);
        await Helpers.CreateWorkflow(a, workflow);
        await Helpers.Register(a, agent, "s", workflow);
        string workId = (await Helpers.CreateWork(api.PortalClient("operator"), workflow))["workId"].S();
        await Helpers.Poll(a, agent);
        Assert.Equal(HttpStatusCode.OK, (await Helpers.Claim(a, agent, workId)).Status);
        return (a, workId);
    }

    private static object Event(long seq, string type, JsonObject? data = null) =>
        new { seq, type, time = DateTimeOffset.UtcNow, data = data ?? new JsonObject() };

    [Fact]
    public async Task Events_and_the_result_finish_the_work_once()
    {
        (HttpClient a, string workId) = await ClaimedWork("ev-a", "wf-ev");
        string runId = NewRun();
        var result = new JsonObject
        {
            ["runId"] = runId, ["status"] = "partiallySucceeded", ["revision"] = 1, ["configHash"] = "h1", ["instanceId"] = "ev-a",
            ["summary"] = new JsonArray(
                new JsonObject { ["group"] = new JsonObject { ["terminal"] = "T1" }, ["matched"] = 3, ["firstTs"] = 1796032800000000000, ["lastTs"] = 1796036400000000000 },
                new JsonObject { ["group"] = new JsonObject { ["terminal"] = "T2" }, ["matched"] = 0 }),
        };
        object batch1 = new { agentId = "ev-a", workId, events = new[] { Event(1, "run.started"), Event(2, "stage.started") } };
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync($"/runs/{runId}/events", batch1)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync($"/runs/{runId}/events", batch1)).StatusCode); // A resend.
        object batch2 = new { agentId = "ev-a", workId, events = new[] { Event(3, "run.finished"), Event(4, "run.result", result) } };
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync($"/runs/{runId}/events", batch2)).StatusCode);

        Assert.Equal(4, await api.WithDb(db => db.RunEvents.CountAsync(e => e.RunId == runId)));
        WorkItem w = await api.WithDb(db => db.WorkItems.AsNoTracking().FirstAsync(x => x.WorkId == workId));
        Assert.Equal((WorkStatus.Finished, "partiallySucceeded", runId), (w.Status, w.ResultStatus, w.RunId));
        Run run = await api.WithDb(db => db.Runs.AsNoTracking().FirstAsync(r => r.RunId == runId));
        Assert.Equal((RunOrigins.Work, 4L, "h1"), (run.Origin, run.LastSeq, run.ConfigHash));
        List<RunSummary> summaries = await api.WithDb(db => db.RunSummaries.AsNoTracking().Where(s => s.RunId == runId).OrderBy(s => s.Terminal).ToListAsync());
        Assert.Equal([3L, 0L], summaries.Select(s => s.Matched));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1796032800), summaries[0].FirstTs);

        using HttpClient viewer = api.PortalClient("viewer");
        JsonObject detail = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/runs/{runId}"))!;
        Assert.Equal("partiallySucceeded", detail["result"]!["status"].S());
    }

    [Fact]
    public async Task Events_of_unknown_or_foreign_work_are_refused()
    {
        (HttpClient a, string workId) = await ClaimedWork("ev-b", "wf-ev2");
        using HttpClient other = await api.AgentClient("ev-c");
        string runId = NewRun();
        Assert.Equal(HttpStatusCode.NotFound, (await a.PostAsJsonAsync($"/runs/{runId}/events",
            new { agentId = "ev-b", workId = "nope", events = new[] { Event(1, "run.started") } })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await other.PostAsJsonAsync($"/runs/{runId}/events",
            new { agentId = "ev-c", workId, events = new[] { Event(1, "run.started") } })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await a.PostAsJsonAsync("/runs/not-a-ulid/events",
            new { agentId = "ev-b", workId, events = new[] { Event(1, "run.started") } })).StatusCode);
    }

    [Fact]
    public async Task Rows_are_stored_once_with_their_hash_checked()
    {
        using HttpClient a = await api.AgentClient("in-a");
        string runId = NewRun();
        JsonObject batch = Rows.Batch(0,
            Rows.Detail("in-a", runId, "timeout after 30s", line: 1),
            Rows.Detail("in-a", runId, "timeout after 45s", line: 2),
            Rows.Detail("in-a", runId, "disk full", line: 3, tamperedHash: new string('a', 64)));
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/rows", batch)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/rows", batch)).StatusCode); // fbmdr retried.

        List<ReportRow> rows = await api.WithDb(db => db.ReportRows.AsNoTracking().Where(r => r.RunId == runId).OrderBy(r => r.Line).ToListAsync());
        Assert.Equal(3, rows.Count);
        Assert.Equal([true, true, false], rows.Select(r => r.HashOk));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1796032800), rows[0].Ts);
        Assert.Equal(rows[0].EmbeddingTextId, rows[1].EmbeddingTextId); // Same statement, one embedding text.
        Assert.Contains("\"msg\"", rows[0].Fields, StringComparison.Ordinal);

        Run run = await api.WithDb(db => db.Runs.AsNoTracking().FirstAsync(r => r.RunId == runId));
        Assert.Equal((RunOrigins.Local, 3L, 1L, RunStatus.Unknown), (run.Origin, run.RowCount, run.HashMismatchCount, run.Status));

        using HttpClient viewer = api.PortalClient("viewer");
        JsonObject failed = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/rows?runId={runId}&hashFailed=true"))!;
        Assert.Equal(1, failed["total"]!.GetValue<int>());
        JsonObject byAttr = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/rows?runId={runId}&attrs={Uri.EscapeDataString("{\"level\":\"ERROR\"}")}&text=TIMEOUT"))!;
        Assert.Equal(2, byAttr["total"]!.GetValue<int>());
        string csv = await viewer.GetStringAsync($"/api/v1/rows/export?runId={runId}");
        Assert.Equal(4, csv.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
    }

    [Fact]
    public async Task The_row_histogram_counts_rows_per_bucket_and_terminal()
    {
        using HttpClient a = await api.AgentClient("hist-a");
        string runId = NewRun();
        const long At10 = 1796032800000000000; // 2026-11-30T10:00:00Z
        const long Second = 1_000_000_000;
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/rows", Rows.Batch(0,
            Rows.Detail("hist-a", runId, "a", terminal: "T1", line: 1, ts: At10),
            Rows.Detail("hist-a", runId, "b", terminal: "T1", line: 2, ts: At10 + 30 * Second),
            Rows.Detail("hist-a", runId, "c", terminal: "T1", line: 3, ts: At10 + 300 * Second),
            Rows.Detail("hist-a", runId, "d", terminal: "T2", line: 4, ts: At10 + 60 * Second),
            Rows.Detail("hist-a", runId, "e", terminal: "T2", line: 5, ts: At10 + 7200 * Second),
            Rows.Detail("hist-a", runId, "f", terminal: "T2", line: 6, ts: null)))).StatusCode);

        using HttpClient viewer = api.PortalClient("viewer");
        string range = $"runId={runId}&from=2026-11-30T10:00:00Z&to=2026-11-30T11:00:00Z&buckets=12";
        JsonObject h = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/rows/histogram?{range}&by=terminal"))!;
        Assert.Equal(300, h["bucketSeconds"]!.GetValue<long>());
        Assert.Equal(12, h["buckets"]!.GetValue<int>());
        Assert.Equal(new DateTimeOffset(2026, 11, 30, 10, 0, 0, TimeSpan.Zero), h["start"]!.GetValue<DateTimeOffset>());
        Assert.Equal(4, h["total"]!.GetValue<long>()); // Outside the range or without a time: not counted.
        JsonArray series = h["series"]!.AsArray();
        Assert.Equal(["T1", "T2"], series.Select(x => x!["key"].S()));
        Assert.Equal([2L, 1L, 0L], series[0]!["counts"]!.AsArray().Take(3).Select(c => c!.GetValue<long>()));
        Assert.Equal([1L, 0L], series[1]!["counts"]!.AsArray().Take(2).Select(c => c!.GetValue<long>()));

        // Series past maxSeries are added up in one series without a key.
        JsonObject one = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/rows/histogram?{range}&by=terminal&maxSeries=1"))!;
        JsonNode other = one["series"]!.AsArray().Single()!;
        Assert.Null(other["key"]);
        Assert.Equal(4, other["total"]!.GetValue<long>());

        Assert.Equal(HttpStatusCode.BadRequest, (await viewer.GetAsync($"/api/v1/rows/histogram?runId={runId}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await viewer.GetAsync($"/api/v1/rows/histogram?{range}&by=colour")).StatusCode);
    }

    [Fact]
    public async Task The_row_series_reduces_a_numeric_field_per_bucket()
    {
        using HttpClient a = await api.AgentClient("ser-a");
        string runId = NewRun();
        const long At10 = 1796032800000000000; // 2026-11-30T10:00:00Z
        const long Second = 1_000_000_000;
        JsonObject Row(string raw, int line, long ts, JsonNode? duration, string? latency)
        {
            var attrs = new JsonObject { ["level"] = "ERROR" };
            if (latency is not null) attrs["latency"] = latency;
            JsonObject d = Rows.Detail("ser-a", runId, raw, line: line, ts: ts, attrs: attrs);
            d["duration_ms"] = duration;
            return d;
        }
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/rows", Rows.Batch(0,
            Row("a", 1, At10, 10, "35"),
            Row("b", 2, At10 + 30 * Second, 30.5, "40"),
            Row("c", 3, At10 + 60 * Second, 20, "x"),
            Row("d", 4, At10 + 310 * Second, 5, null),
            Row("e", 5, At10 + 320 * Second, "n/a", null)))).StatusCode);

        using HttpClient viewer = api.PortalClient("viewer");
        string range = $"runId={runId}&from=2026-11-30T10:00:00Z&to=2026-11-30T11:00:00Z&buckets=12";
        JsonObject s = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/rows/series?{range}&field=duration_ms"))!;
        Assert.Equal(300, s["bucketSeconds"]!.GetValue<long>());
        Assert.Equal(12, s["buckets"]!.GetValue<int>());
        Assert.Equal(4, s["total"]!.GetValue<long>()); // "n/a" is not a number.
        double? At(string key, int i) => s[key]![i]?.GetValue<double>();
        Assert.Equal(3, s["counts"]![0]!.GetValue<long>());
        Assert.Equal((10.0, 30.5, 20.17, 10.0, 20.0), (At("min", 0), At("max", 0), At("avg", 0)!.Value is var v ? Math.Round(v, 2) : 0, At("first", 0), At("last", 0)));
        Assert.Equal(1, s["counts"]![1]!.GetValue<long>());
        Assert.Equal(0, s["counts"]![2]!.GetValue<long>());
        Assert.Null(s["min"]![2]);

        // Parsed attributes are text; numeric text counts, other text does not.
        JsonObject attrs = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/rows/series?{range}&field=latency&source=attrs"))!;
        Assert.Equal(2, attrs["total"]!.GetValue<long>());
        Assert.Equal(40.0, attrs["max"]![0]!.GetValue<double>());

        Assert.Equal(HttpStatusCode.BadRequest, (await viewer.GetAsync($"/api/v1/rows/series?{range}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await viewer.GetAsync($"/api/v1/rows/series?{range}&field=a;drop")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await viewer.GetAsync($"/api/v1/rows/series?{range}&field=x&source=raw")).StatusCode);
    }

    [Fact]
    public async Task Rows_of_another_agent_or_of_mixed_runs_are_refused()
    {
        using HttpClient a = await api.AgentClient("in-b");
        string runId = NewRun();
        Assert.Equal(HttpStatusCode.Forbidden, (await a.PostAsJsonAsync("/ingest/rows", Rows.Batch(0, Rows.Detail("in-other", runId, "x")))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await a.PostAsJsonAsync("/ingest/rows",
            Rows.Batch(0, Rows.Detail("in-b", runId, "x"), Rows.Detail("in-b", NewRun(), "y")))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await a.PostAsJsonAsync("/ingest/rows", new JsonObject { ["rows"] = new JsonArray() })).StatusCode);

        // A run that belongs to another agent.
        using HttpClient c = await api.AgentClient("in-c");
        Assert.Equal(HttpStatusCode.NoContent, (await c.PostAsJsonAsync("/ingest/rows", Rows.Batch(0, Rows.Detail("in-c", runId, "x")))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await a.PostAsJsonAsync("/ingest/rows", Rows.Batch(1, Rows.Detail("in-b", runId, "x")))).StatusCode);
    }

    [Fact]
    public async Task Summaries_from_the_reporter_and_from_the_result_meet_in_one_row()
    {
        (HttpClient a, string workId) = await ClaimedWork("sm-a", "wf-sm");
        string runId = NewRun();
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/summaries",
            Rows.Batch(0, Rows.Summary("sm-a", runId, "T1", 5), Rows.Summary("sm-a", runId, "T2", 0)))).StatusCode);
        Run early = await api.WithDb(db => db.Runs.AsNoTracking().FirstAsync(r => r.RunId == runId));
        Assert.Equal(RunOrigins.Local, early.Origin);

        var result = new JsonObject
        {
            ["status"] = "succeeded",
            ["summary"] = new JsonArray(new JsonObject { ["group"] = new JsonObject { ["terminal"] = "T1" }, ["matched"] = 5 }),
        };
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync($"/runs/{runId}/events",
            new { agentId = "sm-a", workId, events = new[] { Event(1, "run.result", result) } })).StatusCode);

        List<RunSummary> s = await api.WithDb(db => db.RunSummaries.AsNoTracking().Where(x => x.RunId == runId).ToListAsync());
        Assert.Equal(2, s.Count);
        Run late = await api.WithDb(db => db.Runs.AsNoTracking().FirstAsync(r => r.RunId == runId));
        Assert.Equal((RunOrigins.Work, workId), (late.Origin, late.WorkId));

        using HttpClient viewer = api.PortalClient("viewer");
        JsonArray totals = (await viewer.GetFromJsonAsync<JsonArray>("/api/v1/summaries/totals?workflow=wf-rows&by=terminal"))!;
        Assert.Contains(totals, t => t!["terminal"].S() == "T1" && t["matched"]!.GetValue<long>() >= 5);
    }

    [Fact]
    public async Task Daily_totals_use_the_day_the_events_happened()
    {
        using HttpClient a = await api.AgentClient("day-a");
        string run1 = NewRun(), run2 = NewRun();
        static JsonObject OnDay(string runId, string terminal, string day, long matched)
        {
            JsonObject s = Rows.Summary("day-a", runId, terminal, matched);
            s["day"] = day;
            return s;
        }
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/summaries", Rows.Batch(0,
            OnDay(run1, "T1", "2026-11-28", 4), OnDay(run1, "T1", "2026-11-29", 6), OnDay(run1, "T2", "", 0)))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/summaries", Rows.Batch(1,
            OnDay(run2, "T1", "2026-11-29", 1), Rows.Summary("day-a", run2, "T3", 2)))).StatusCode);

        using HttpClient viewer = api.PortalClient("viewer");
        JsonArray byDay = (await viewer.GetFromJsonAsync<JsonArray>($"/api/v1/summaries/totals?runId={run1}&by=day"))!;
        // Received today, but counted on the days the events happened. The terminal with nothing found has no day.
        Assert.Equal(["null:0", "2026-11-28:4", "2026-11-29:6"],
            byDay.Select(t => $"{t!["day"]?.GetValue<string>() ?? "null"}:{t["matched"]!.GetValue<long>()}"));

        JsonArray both = (await viewer.GetFromJsonAsync<JsonArray>("/api/v1/summaries/totals?workflow=wf-rows&by=terminal,day"))!;
        JsonNode t1 = both.Single(t => t!["terminal"].S() == "T1" && t["day"]?.GetValue<string>() == "2026-11-29")!;
        Assert.True(t1["matched"]!.GetValue<long>() >= 7);
        Assert.True(t1["runs"]!.GetValue<int>() >= 2);
        // A summary not grouped by day has no day.
        Assert.Contains(both, t => t!["terminal"].S() == "T3" && t["day"] is null);
    }

    [Fact]
    public async Task Summary_time_filters_use_the_event_time()
    {
        using HttpClient a = await api.AgentClient("evt-a");
        string runId = NewRun();
        static JsonObject OnDay(string runId, string terminal, string day, long matched)
        {
            JsonObject s = Rows.Summary("evt-a", runId, terminal, matched);
            s["day"] = day;
            s["first_ts"] = day == "" ? null : $"{day}T08:00:00Z";
            s["last_ts"] = day == "" ? null : $"{day}T09:00:00Z";
            return s;
        }
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/summaries", Rows.Batch(0,
            OnDay(runId, "T1", "2026-11-28", 4), OnDay(runId, "T1", "2026-11-29", 6), OnDay(runId, "T2", "", 0)))).StatusCode);

        using HttpClient viewer = api.PortalClient("viewer");
        string Range(DateTimeOffset from, DateTimeOffset to) =>
            $"runId={runId}&from={Uri.EscapeDataString(from.ToString("O"))}&to={Uri.EscapeDataString(to.ToString("O"))}";

        // All three were received now; only the one whose events happened on the 29th is in the range.
        string nov29 = Range(new DateTimeOffset(2026, 11, 29, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 11, 30, 0, 0, 0, TimeSpan.Zero));
        JsonArray totals = (await viewer.GetFromJsonAsync<JsonArray>($"/api/v1/summaries/totals?{nov29}&by=day"))!;
        Assert.Equal(["2026-11-29:6"], totals.Select(t => $"{t!["day"]?.GetValue<string>()}:{t["matched"]!.GetValue<long>()}"));
        JsonObject list = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/summaries?{nov29}"))!;
        Assert.Equal(1, list["total"]!.GetValue<int>());

        // A range with an offset other than UTC means the same instant.
        string nov29Athens = Range(new DateTimeOffset(2026, 11, 29, 2, 0, 0, TimeSpan.FromHours(2)), new DateTimeOffset(2026, 11, 30, 2, 0, 0, TimeSpan.FromHours(2)));
        Assert.Single((await viewer.GetFromJsonAsync<JsonArray>($"/api/v1/summaries/totals?{nov29Athens}&by=day"))!);

        // "Nothing found" has no event times, so it falls in the range it was received in.
        DateTimeOffset now = api.Time.GetUtcNow();
        JsonArray recent = (await viewer.GetFromJsonAsync<JsonArray>($"/api/v1/summaries/totals?{Range(now.AddHours(-1), now.AddHours(1))}&by=terminal"))!;
        Assert.Equal(["T2:0"], recent.Select(t => $"{t!["terminal"].S()}:{t["matched"]!.GetValue<long>()}"));
    }

    [Fact]
    public async Task Cycle_rows_make_a_cycle_run()
    {
        using HttpClient a = await api.AgentClient("cy-a");
        string runId = NewRun();
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/rows", Rows.Batch(0, Rows.Detail("cy-a", runId, "x", cycleId: "CYC1")))).StatusCode);
        Run run = await api.WithDb(db => db.Runs.AsNoTracking().FirstAsync(r => r.RunId == runId));
        Assert.Equal((RunOrigins.Cycle, "CYC1"), (run.Origin, run.CycleId));
    }

    [Fact]
    public async Task Gzip_compressed_row_batches_are_ingested()
    {
        using HttpClient a = await api.AgentClient("gz-a");
        string runId = NewRun();
        JsonObject batch = Rows.Batch(0, Enumerable.Range(1, 80).Select(i => Rows.Detail("gz-a", runId, $"gzip event {i}", line: i)).ToArray());
        using var ms = new MemoryStream();
        await using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        {
            await gz.WriteAsync(Encoding.UTF8.GetBytes(batch.ToJsonString()));
        }
        using var content = new ByteArrayContent(ms.ToArray());
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        content.Headers.ContentEncoding.Add("gzip");
        HttpResponseMessage resp = await a.PostAsync("/ingest/rows", content);
        Assert.Equal(HttpStatusCode.NoContent, resp.StatusCode);

        Run run = await api.WithDb(db => db.Runs.AsNoTracking().FirstAsync(r => r.RunId == runId));
        Assert.Equal((80L, 0L), (run.RowCount, run.HashMismatchCount));
    }

    [Fact]
    public async Task Concurrent_row_batches_for_same_run_ingest_without_deadlock()
    {
        using HttpClient a = await api.AgentClient("conc-a");
        string runId = NewRun();
        Task<HttpResponseMessage>[] posts = Enumerable.Range(0, 8).Select(req =>
        {
            JsonObject[] rows = Enumerable.Range(1, 70)
                .Select(i => Rows.Detail("conc-a", runId, $"shared timeout {(i % 3) + 1}s on req {req}", line: req * 100 + i))
                .ToArray();
            return a.PostAsJsonAsync("/ingest/rows", Rows.Batch(req, rows));
        }).ToArray();

        HttpResponseMessage[] responses = await Task.WhenAll(posts);
        Assert.All(responses, r => Assert.Equal(HttpStatusCode.NoContent, r.StatusCode));

        Run run = await api.WithDb(db => db.Runs.AsNoTracking().FirstAsync(r => r.RunId == runId));
        Assert.Equal((560L, 0L), (run.RowCount, run.HashMismatchCount));
        Assert.Equal((560, 1), await LinkedTextStats(runId));
    }

    [Fact]
    public async Task A_batch_does_not_wait_for_another_batch_that_shares_its_texts()
    {
        using HttpClient a = await api.AgentClient("wait-a");
        string runId = NewRun();
        JsonObject Batch(int request, int line) => Rows.Batch(request, Rows.Detail("wait-a", runId, "text shared by two batches", line: line));
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/rows", Batch(0, 1))).StatusCode);
        // The row with line 999999 stops in the middle of its COPY until the test releases the advisory lock.
        await api.WithDb(db => db.Database.ExecuteSqlAsync($"""
            CREATE FUNCTION test_hold_row() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF NEW.line = 999999 THEN PERFORM pg_advisory_xact_lock(999999); END IF;
                RETURN NEW;
            END $$;
            CREATE TRIGGER tr_test_hold_row BEFORE INSERT ON report_rows FOR EACH ROW EXECUTE FUNCTION test_hold_row();
            """));
        await using var gate = new NpgsqlConnection(api.ConnectionString);
        await gate.OpenAsync();
        await using NpgsqlTransaction hold = await gate.BeginTransactionAsync();
        await using (var cmd = new NpgsqlCommand("SELECT pg_advisory_xact_lock(999999)", gate, hold))
        {
            await cmd.ExecuteNonQueryAsync();
        }

        Task<HttpResponseMessage> held = a.PostAsJsonAsync("/ingest/rows", Batch(1, 999999));
        Task<HttpResponseMessage>? other = null;
        try
        {
            for (int i = 0; i < 200 && await api.WithDb(AdvisoryWaiters) == 0; i++)
            {
                await Task.Delay(50);
            }
            Assert.Equal(1, await api.WithDb(AdvisoryWaiters));
            other = a.PostAsJsonAsync("/ingest/rows", Batch(2, 2));
            Assert.Same(other, await Task.WhenAny(other, Task.Delay(TimeSpan.FromSeconds(10))));
            Assert.False(held.IsCompleted);
        }
        finally
        {
            await hold.RollbackAsync();
            await held;
            if (other is not null)
            {
                await other;
            }
        }
        Assert.Equal(HttpStatusCode.NoContent, (await held).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await other!).StatusCode);
        Assert.Equal((3, 1), await LinkedTextStats(runId));
    }

    private static Task<int> AdvisoryWaiters(FbmcpDbContext db) =>
        db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM pg_locks
            WHERE locktype = 'advisory' AND NOT granted AND database = (SELECT oid FROM pg_database WHERE datname = current_database())
            """).SingleAsync();

    /// <summary>Count of rows with an embedding_text_id and the count of deduplicated embedding_texts rows they point at.</summary>
    private Task<(int LinkedRows, int DistinctTexts)> LinkedTextStats(string runId) =>
        api.WithDb(async db =>
        {
            List<byte[]?> ids = await db.ReportRows.Where(r => r.RunId == runId && r.EmbeddingTextId != null)
                .Select(r => r.EmbeddingTextId).ToListAsync();
            List<byte[]?> distinct = ids.DistinctBy(id => Convert.ToHexString(id!)).ToList();
            int existing = await db.EmbeddingTexts.CountAsync(t => distinct.Contains(t.Id));
            return (ids.Count, existing);
        });
}
