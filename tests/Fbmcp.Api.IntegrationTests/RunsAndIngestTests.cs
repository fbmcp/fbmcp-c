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
        await Helpers.CreateWorkflow(api, workflow);
        await Helpers.Register(a, agent, "s", workflow, "wf-rows"); // Rows' default workflow too.
        string workId = (await Helpers.CreateWork(api.PortalClient("operator"), workflow))["workId"].S();
        await Helpers.Poll(a, agent);
        Assert.Equal(HttpStatusCode.OK, (await Helpers.Claim(a, agent, workId)).Status);
        return (a, workId);
    }

    private static object Event(long seq, string type, JsonObject? data = null) =>
        new { seq, type, time = DateTimeOffset.UtcNow, data = data ?? new JsonObject() };

    [Fact]
    public async Task Rows_and_summaries_of_a_workflow_the_agent_did_not_register_are_refused()
    {
        using HttpClient a = await api.IngestClient("scope-in", "wf-mine");
        string runId = NewRun();
        JsonObject row = Rows.Detail("scope-in", runId, "x");
        row["workflow"] = "wf-theirs";
        using HttpResponseMessage rows = await a.PostAsJsonAsync("/ingest/rows", Rows.Batch(0, row));
        Assert.Equal(HttpStatusCode.Forbidden, rows.StatusCode);
        Assert.Equal(0, await api.WithDb(db => Helpers.StoredRows(db, runId)));
    }

    [Fact]
    public async Task Events_and_the_result_finish_the_work_once()
    {
        (HttpClient a, string workId) = await ClaimedWork("ev-a", "wf-ev");
        string runId = NewRun();
        var result = new JsonObject
        {
            ["runId"] = runId,
            ["status"] = "partiallySucceeded",
            ["revision"] = 1,
            ["configHash"] = "h1",
            ["instanceId"] = "ev-a",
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
    public async Task Rows_are_stored_once()
    {
        using HttpClient a = await api.IngestClient("in-a");
        string runId = NewRun();
        JsonObject batch = Rows.Batch(0,
            Rows.Detail("in-a", runId, "timeout after 30s", line: 1),
            Rows.Detail("in-a", runId, "timeout after 45s", line: 2),
            Rows.Detail("in-a", runId, "disk full", line: 3));
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/rows", batch)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/rows", batch)).StatusCode); // fbmdr retried.

        Assert.Equal(3, await api.WithDb(db => Helpers.StoredRows(db, runId)));
        Run run = await api.WithDb(db => db.Runs.AsNoTracking().FirstAsync(r => r.RunId == runId));
        Assert.Equal((RunOrigins.Local, 3L, RunStatus.Running), (run.Origin, run.RowCount, run.Status));

        // Rows come back from their segment as they were sent.
        using HttpClient viewer = api.PortalClient("viewer");
        JsonObject page = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/rows?runId={runId}&size=10"))!;
        JsonArray items = page["items"]!.AsArray();
        Assert.Equal(3, page["total"]!.GetValue<int>());
        JsonObject first = items.Select(i => i!.AsObject()).Single(i => i["line"]!.GetValue<long>() == 1);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1796032800), first["ts"]!.GetValue<DateTimeOffset>());
        Assert.Equal("timeout after 30s", first["raw"]!.GetValue<string>());
        Assert.Equal("ERROR", first["attrs"]!["level"]!.GetValue<string>());
        Assert.Equal("timeout after 30s", first["attrs"]!["msg"]!.GetValue<string>());
        Assert.Equal(("T42", "/data/in/a.zip", "logs/app.log"), (first["terminal"]!.GetValue<string>(), first["archive"]!.GetValue<string>(), first["file"]!.GetValue<string>()));
        JsonObject one = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/rows/{first["id"]!.GetValue<long>()}"))!;
        Assert.Equal("timeout after 30s", one["raw"]!.GetValue<string>());

        JsonObject byAttr = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/rows?runId={runId}&attrs={Uri.EscapeDataString("{\"level\":\"ERROR\"}")}&text=TIMEOUT"))!;
        Assert.Equal(2, byAttr["total"]!.GetValue<int>());
    }

    [Fact]
    public async Task The_row_histogram_counts_rows_per_bucket_and_terminal()
    {
        using HttpClient a = await api.IngestClient("hist-a");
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

        // Several workflows, separated by commas, match any of them.
        JsonObject some = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/rows/histogram?{range}&by=terminal&workflow=nothing-here,wf-rows"))!;
        Assert.Equal(4, some["total"]!.GetValue<long>());
        JsonObject none = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/rows/histogram?{range}&by=terminal&workflow=nothing-here,nor-here"))!;
        Assert.Equal(0, none["total"]!.GetValue<long>());

        // Terminals stop at 20 series; split by workflow, every workflow can have its own (up to 200).
        Assert.Equal(HttpStatusCode.BadRequest, (await viewer.GetAsync($"/api/v1/rows/histogram?{range}&by=terminal&maxSeries=21")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync($"/api/v1/rows/histogram?{range}&by=workflow&maxSeries=200")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await viewer.GetAsync($"/api/v1/rows/histogram?{range}&by=workflow&maxSeries=201")).StatusCode);

        Assert.Equal(HttpStatusCode.BadRequest, (await viewer.GetAsync($"/api/v1/rows/histogram?runId={runId}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await viewer.GetAsync($"/api/v1/rows/histogram?{range}&by=colour")).StatusCode);
    }

    [Fact]
    public async Task The_row_series_reduces_a_numeric_field_per_bucket()
    {
        using HttpClient a = await api.IngestClient("ser-a");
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
        JsonObject s = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/rows/series?{range}&attr=duration_ms"))!;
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
        JsonObject attrs = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/rows/series?{range}&attr=latency"))!;
        Assert.Equal(2, attrs["total"]!.GetValue<long>());
        Assert.Equal(40.0, attrs["max"]![0]!.GetValue<double>());

        Assert.Equal(HttpStatusCode.BadRequest, (await viewer.GetAsync($"/api/v1/rows/series?{range}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await viewer.GetAsync($"/api/v1/rows/series?{range}&attr=a;drop")).StatusCode);
    }

    [Fact]
    public async Task The_row_attrs_list_the_numeric_attributes_with_their_ranges()
    {
        using HttpClient a = await api.IngestClient("attrs-a", "wf-attrs-other");
        string runId = NewRun();
        const long At10 = 1796032800000000000; // 2026-11-30T10:00:00Z
        const long Second = 1_000_000_000;
        JsonObject Row(string raw, int line, long? ts, JsonNode? duration, string? latency, string terminal = "T1")
        {
            var attrs = new JsonObject { ["level"] = "ERROR" };
            if (latency is not null) attrs["latency"] = latency;
            JsonObject d = Rows.Detail("attrs-a", runId, raw, terminal: terminal, line: line, ts: ts, attrs: attrs);
            d["duration_ms"] = duration;
            return d;
        }
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/rows", Rows.Batch(0,
            Row("a", 1, At10 + 10 * Second, 999, null),          // Before the range, in its first partial minute.
            Row("b", 2, At10 + 45 * Second, 10, "35"),           // The first partial minute, inside the range.
            Row("c", 3, At10 + 90 * Second, 30.5, "40", "T2"),   // A whole minute, from the rollups.
            Row("d", 4, At10 + 120 * Second, 20, "x"),           // "x" is not a number.
            Row("e", 5, At10 + 4000 * Second, 5, null),          // After the range.
            Row("f", 6, null, 7, null)))).StatusCode);           // Without a time.

        // Another workflow's rows must not leak into a workflow-filtered answer.
        string otherRun = NewRun();
        JsonObject other = Rows.Detail("attrs-a", otherRun, "g", line: 1, ts: At10 + 90 * Second);
        other["workflow"] = "wf-attrs-other";
        other["other_only"] = 1;
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/rows", Rows.Batch(0, other))).StatusCode);

        using HttpClient viewer = api.PortalClient("viewer");
        string range = "from=2026-11-30T10:00:30Z&to=2026-11-30T10:03:00Z";

        // The run's own rows only: 999, 5 and 7 are outside the range or without a time.
        // Most values first; "level" and "msg" are not numeric.
        JsonArray mine = (await viewer.GetFromJsonAsync<JsonArray>($"/api/v1/rows/attrs?{range}&runId={runId}"))!;
        Assert.Equal(["duration_ms", "latency"], mine.Select(x => x!["attr"].S()));
        JsonObject duration = mine[0]!.AsObject();
        Assert.Equal((3L, 10.0, 30.5), (duration["count"]!.GetValue<long>(), duration["min"]!.GetValue<double>(), duration["max"]!.GetValue<double>()));
        JsonObject latency = mine[1]!.AsObject();
        Assert.Equal((2L, 35.0, 40.0), (latency["count"]!.GetValue<long>(), latency["min"]!.GetValue<double>(), latency["max"]!.GetValue<double>()));

        // Another workflow's answer holds only its own attribute.
        JsonArray byWorkflow = (await viewer.GetFromJsonAsync<JsonArray>($"/api/v1/rows/attrs?{range}&workflow=wf-attrs-other"))!;
        Assert.Equal(["other_only"], byWorkflow.Select(x => x!["attr"].S()));
        Assert.Equal(1, byWorkflow[0]!["count"]!.GetValue<long>());

        JsonArray byTerminal = (await viewer.GetFromJsonAsync<JsonArray>($"/api/v1/rows/attrs?{range}&runId={runId}&terminal=T2"))!;
        Assert.Equal(["duration_ms", "latency"], byTerminal.Select(x => x!["attr"].S()));
        Assert.Equal((1L, 30.5, 30.5), (byTerminal[0]!["count"]!.GetValue<long>(), byTerminal[0]!["min"]!.GetValue<double>(), byTerminal[0]!["max"]!.GetValue<double>()));

        // A range inside one minute decodes segments instead of rollups.
        JsonArray narrow = (await viewer.GetFromJsonAsync<JsonArray>($"/api/v1/rows/attrs?runId={runId}&from=2026-11-30T10:00:40Z&to=2026-11-30T10:00:50Z"))!;
        Assert.Equal(["duration_ms", "latency"], narrow.Select(x => x!["attr"].S()));
        Assert.Equal(1, narrow[0]!["count"]!.GetValue<long>());

        Assert.Equal(HttpStatusCode.BadRequest, (await viewer.GetAsync($"/api/v1/rows/attrs?runId={runId}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await viewer.GetAsync("/api/v1/rows/attrs?from=2026-11-30T11:00:00Z&to=2026-11-30T10:00:00Z")).StatusCode);
    }

    [Fact]
    public async Task Rows_of_another_agent_or_of_mixed_runs_are_refused()
    {
        using HttpClient a = await api.IngestClient("in-b");
        string runId = NewRun();
        Assert.Equal(HttpStatusCode.Forbidden, (await a.PostAsJsonAsync("/ingest/rows", Rows.Batch(0, Rows.Detail("in-other", runId, "x")))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await a.PostAsJsonAsync("/ingest/rows",
            Rows.Batch(0, Rows.Detail("in-b", runId, "x"), Rows.Detail("in-b", NewRun(), "y")))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await a.PostAsJsonAsync("/ingest/rows", new JsonObject { ["rows"] = new JsonArray() })).StatusCode);

        // A run that belongs to another agent.
        using HttpClient c = await api.IngestClient("in-c");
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
        using HttpClient a = await api.IngestClient("day-a");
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

        // All workflows in one request: one row per workflow and day, with the workflow named.
        JsonArray byWorkflow = (await viewer.GetFromJsonAsync<JsonArray>($"/api/v1/summaries/totals?runId={run1}&by=workflow,day"))!;
        Assert.All(byWorkflow, t => Assert.Equal("wf-rows", t!["workflow"].S()));
        Assert.Contains(byWorkflow, t => t!["day"]?.GetValue<string>() == "2026-11-29" && t["matched"]!.GetValue<long>() == 6);
    }

    [Fact]
    public async Task Summaries_of_several_workflows_add_up_those_and_no_others()
    {
        using HttpClient a = await api.IngestClient("multi-a", "wf-multi-a", "wf-multi-b", "wf-multi-c");
        static JsonObject Of(string workflow, string runId, string terminal, long matched)
        {
            JsonObject s = Rows.Summary("multi-a", runId, terminal, matched);
            s["workflow"] = workflow;
            return s;
        }
        string r1 = NewRun(), r2 = NewRun(), r3 = NewRun();
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/summaries", Rows.Batch(0, Of("wf-multi-a", r1, "T1", 3)))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/summaries", Rows.Batch(1, Of("wf-multi-b", r2, "T1", 4)))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/summaries", Rows.Batch(2, Of("wf-multi-c", r3, "T1", 100)))).StatusCode);

        using HttpClient viewer = api.PortalClient("viewer");
        // Totals: the two named workflows added up, the third left out; a space after the comma is fine.
        JsonArray byTerminal = (await viewer.GetFromJsonAsync<JsonArray>("/api/v1/summaries/totals?workflow=wf-multi-a,%20wf-multi-b&by=terminal"))!;
        Assert.Equal(7, Assert.Single(byTerminal)!["matched"]!.GetValue<long>());
        JsonArray byWorkflow = (await viewer.GetFromJsonAsync<JsonArray>("/api/v1/summaries/totals?workflow=wf-multi-a,wf-multi-b&by=workflow"))!;
        Assert.Equal(["wf-multi-a:3", "wf-multi-b:4"],
            byWorkflow.Select(t => $"{t!["workflow"].S()}:{t["matched"]!.GetValue<long>()}"));

        // The list of summary rows takes the same filter.
        JsonObject page = (await viewer.GetFromJsonAsync<JsonObject>("/api/v1/summaries?workflow=wf-multi-a,wf-multi-b"))!;
        Assert.Equal(2, page["total"]!.GetValue<int>());
    }

    [Fact]
    public async Task Overview_gives_every_workflow_its_baseline_days_and_terminals()
    {
        using HttpClient a = await api.IngestClient("ov-a", "wf-ov");
        await Helpers.CreateWorkflow(api, "wf-ov");
        string runId = NewRun();
        static JsonObject OnDay(string runId, string terminal, string day, long matched)
        {
            JsonObject s = Rows.Summary("ov-a", runId, terminal, matched);
            s["workflow"] = "wf-ov";
            s["day"] = day;
            s["first_ts"] = $"{day}T08:00:00Z";
            s["last_ts"] = $"{day}T09:00:00Z";
            return s;
        }
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/summaries", Rows.Batch(0,
            OnDay(runId, "T1", "2026-11-27", 4), OnDay(runId, "T1", "2026-11-28", 6), OnDay(runId, "T2", "2026-11-28", 2),
            OnDay(runId, "T1", "2026-11-30", 50)))).StatusCode);

        using HttpClient viewer = api.PortalClient("viewer");
        JsonObject overview = (await viewer.GetFromJsonAsync<JsonObject>("/api/v1/overview?at=2026-11-30T12:00:00Z"))!;
        Assert.Equal(14, overview["baselineDays"]!.GetValue<int>());
        JsonObject wf = overview["workflows"]!.AsArray().Select(w => w!.AsObject()).Single(w => w["workflow"].S() == "wf-ov");
        // Whole days before today only: the 30th is today, so it is not a baseline day.
        Assert.Equal(["2026-11-27:4", "2026-11-28:8"],
            wf["days"]!.AsArray().Select(d => $"{d!["day"].S()}:{d["matched"]!.GetValue<long>()}"));
        Assert.Equal(["T1:10", "T2:2"],
            wf["terminalBaseline"]!.AsArray().OrderBy(t => t!["terminal"].S()).Select(t => $"{t!["terminal"].S()}:{t["count"]!.GetValue<long>()}"));
        Assert.StartsWith("2026-11-30T09:00:00", wf["lastTs"].S());

        JsonObject one = (await viewer.GetFromJsonAsync<JsonObject>("/api/v1/overview?at=2026-11-30T12:00:00Z&workflow=wf-ov"))!;
        Assert.Equal(["wf-ov"], one["workflows"]!.AsArray().Select(w => w!["workflow"].S()));
        Assert.Null(one["workflows"]![0]!["thresholds"]);

        // A workflow's own thresholds come back with its overview numbers; an empty object clears them.
        using HttpClient admin = api.PortalClient("admin");
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync("/api/v1/workflows/wf-ov/thresholds",
            new JsonObject { ["thresholds"] = new JsonObject { ["eventsRatio"] = 3, ["failMin"] = 5 } })).StatusCode);
        JsonObject set = (await viewer.GetFromJsonAsync<JsonObject>("/api/v1/overview?at=2026-11-30T12:00:00Z&workflow=wf-ov"))!;
        Assert.Equal(3, set["workflows"]![0]!["thresholds"]!["eventsRatio"]!.GetValue<double>());
        Assert.Equal(5, set["workflows"]![0]!["thresholds"]!["failMin"]!.GetValue<double>());
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync("/api/v1/workflows/wf-ov/thresholds",
            new JsonObject { ["thresholds"] = new JsonObject { ["eventsRatio"] = 0.5, ["bogus"] = 1 } })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PutAsJsonAsync("/api/v1/workflows/wf-ov/thresholds",
            new JsonObject { ["thresholds"] = new JsonObject() })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PutAsJsonAsync("/api/v1/workflows/nope/thresholds",
            new JsonObject { ["thresholds"] = new JsonObject() })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync("/api/v1/workflows/wf-ov/thresholds",
            new JsonObject { ["thresholds"] = new JsonObject() })).StatusCode);
        JsonObject cleared = (await viewer.GetFromJsonAsync<JsonObject>("/api/v1/overview?at=2026-11-30T12:00:00Z&workflow=wf-ov"))!;
        Assert.Null(cleared["workflows"]![0]!["thresholds"]);
    }

    [Fact]
    public async Task Summary_time_filters_use_the_event_time()
    {
        using HttpClient a = await api.IngestClient("evt-a");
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
    public async Task Categories_from_the_reporter_and_from_the_result_meet_in_one_row()
    {
        (HttpClient a, string workId) = await ClaimedWork("cat-a", "wf-cat");
        string runId = NewRun();
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/categories",
            Rows.Batch(0, Rows.Category("cat-a", runId, "exception", "System.TimeoutException", 5, day: "2026-11-30"),
                Rows.Category("cat-a", runId, "exception", "System.IOException", 0, day: "2026-11-30")))).StatusCode);
        Run early = await api.WithDb(db => db.Runs.AsNoTracking().FirstAsync(r => r.RunId == runId));
        Assert.Equal(RunOrigins.Local, early.Origin);

        var result = new JsonObject
        {
            ["status"] = "succeeded",
            ["categories"] = new JsonArray(new JsonObject
            {
                ["name"] = "exception",
                ["value"] = "System.TimeoutException",
                ["day"] = "2026-11-30",
                ["matched"] = 5,
            }),
        };
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync($"/runs/{runId}/events",
            new { agentId = "cat-a", workId, events = new[] { Event(1, "run.result", result) } })).StatusCode);

        List<RunCategory> categories = await api.WithDb(db => db.RunCategories.AsNoTracking().Where(x => x.RunId == runId).ToListAsync());
        Assert.Equal(2, categories.Count);
        Run late = await api.WithDb(db => db.Runs.AsNoTracking().FirstAsync(r => r.RunId == runId));
        Assert.Equal((RunOrigins.Work, workId), (late.Origin, late.WorkId));

        using HttpClient viewer = api.PortalClient("viewer");
        JsonArray totals = (await viewer.GetFromJsonAsync<JsonObject>("/api/v1/categories?workflow=wf-rows&name=exception"))!["items"]!.AsArray();
        Assert.Contains(totals, t => t!["value"].S() == "System.TimeoutException" && t["matched"]!.GetValue<long>() >= 5);

        // Several workflows, separated by commas, match any of them.
        JsonArray some = (await viewer.GetFromJsonAsync<JsonObject>("/api/v1/categories?workflow=nothing-here,wf-rows&name=exception"))!["items"]!.AsArray();
        Assert.Equal(totals.Count, some.Count);
        JsonObject none = (await viewer.GetFromJsonAsync<JsonObject>("/api/v1/categories?workflow=nothing-here,nor-here&name=exception"))!;
        Assert.Empty(none["items"]!.AsArray());
        Assert.Equal(0, none["total"]!.GetValue<int>());
    }

    [Fact]
    public async Task Category_totals_use_the_day_the_events_happened_and_fold_the_rest_into_other()
    {
        using HttpClient a = await api.IngestClient("cat-day");
        string run1 = NewRun(), run2 = NewRun();
        static JsonObject OnDay(string runId, string name, string value, string day, long matched)
        {
            JsonObject c = Rows.Category("cat-day", runId, name, value, matched);
            c["day"] = day;
            return c;
        }
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/categories", Rows.Batch(0,
            OnDay(run1, "exception", "A", "2026-11-28", 4), OnDay(run1, "exception", "A", "2026-11-29", 6),
            OnDay(run1, "exception", "B", "", 3)))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/categories", Rows.Batch(1,
            OnDay(run2, "exception", "A", "2026-11-29", 1), OnDay(run2, "exception", "C", "2026-11-29", 2)))).StatusCode);

        using HttpClient viewer = api.PortalClient("viewer");
        JsonArray byDay = (await viewer.GetFromJsonAsync<JsonArray>($"/api/v1/categories/totals?runId={run1}&name=exception&by=day"))!;
        // Received today, but counted on the days the events happened. A value without a day has no day.
        Assert.Equal(["null:3", "2026-11-28:4", "2026-11-29:6"],
            byDay.Select(t => $"{t!["day"]?.GetValue<string>() ?? "null"}:{t["matched"]!.GetValue<long>()}"));

        // Only the top series is drawn; the rest are left out, never added up into an "other" row.
        JsonArray byValue = (await viewer.GetFromJsonAsync<JsonArray>(
            $"/api/v1/categories/totals?runId={run2}&name=exception&maxSeries=1"))!;
        Assert.Equal(["C:2"], byValue.Select(t => $"{t!["value"]!.GetValue<string>()}:{t["matched"]!.GetValue<long>()}"));

        // Chosen values are drawn whatever their rank.
        JsonArray chosen = (await viewer.GetFromJsonAsync<JsonArray>(
            $"/api/v1/categories/totals?runId={run1}&name=exception&value=B&value=nope"))!;
        Assert.Equal(["B:3"], chosen.Select(t => $"{t!["value"]!.GetValue<string>()}:{t["matched"]!.GetValue<long>()}"));
        Assert.Equal(HttpStatusCode.BadRequest, (await viewer.GetAsync(
            "/api/v1/categories/totals?" + string.Join('&', Enumerable.Range(0, 21).Select(i => $"value=v{i}")))).StatusCode);

        // The ranking has every value, one page at a time, and can be searched.
        JsonObject page1 = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/categories?runId={run1}&name=exception&pageSize=1"))!;
        Assert.Equal(2, page1["total"]!.GetValue<int>());
        Assert.Equal(["A"], page1["items"]!.AsArray().Select(t => t!["value"].S()));
        JsonObject page2 = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/categories?runId={run1}&name=exception&pageSize=1&page=2"))!;
        Assert.Equal(["B"], page2["items"]!.AsArray().Select(t => t!["value"].S()));
        JsonObject past = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/categories?runId={run1}&name=exception&pageSize=1&page=9"))!;
        Assert.Equal(2, past["total"]!.GetValue<int>());
        JsonObject found = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/categories?runId={run1}&name=exception&search=b"))!;
        Assert.Equal(["B"], found["items"]!.AsArray().Select(t => t!["value"].S()));
    }

    [Fact]
    public async Task Category_time_filters_use_the_event_time()
    {
        using HttpClient a = await api.IngestClient("cat-evt");
        string runId = NewRun();
        static JsonObject OnDay(string runId, string value, string day, long matched)
        {
            JsonObject c = Rows.Category("cat-evt", runId, "exception", value, matched);
            c["day"] = day;
            c["first_ts"] = day == "" ? null : $"{day}T08:00:00Z";
            c["last_ts"] = day == "" ? null : $"{day}T09:00:00Z";
            return c;
        }
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/categories", Rows.Batch(0,
            OnDay(runId, "A", "2026-11-28", 4), OnDay(runId, "B", "2026-11-29", 6), OnDay(runId, "C", "", 1)))).StatusCode);

        using HttpClient viewer = api.PortalClient("viewer");
        string Range(DateTimeOffset from, DateTimeOffset to) =>
            $"runId={runId}&name=exception&from={Uri.EscapeDataString(from.ToString("O"))}&to={Uri.EscapeDataString(to.ToString("O"))}";

        // All three were received now; only the one whose events happened on the 29th is in the range.
        string nov29 = Range(new DateTimeOffset(2026, 11, 29, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 11, 30, 0, 0, 0, TimeSpan.Zero));
        JsonArray totals = (await viewer.GetFromJsonAsync<JsonArray>($"/api/v1/categories/totals?{nov29}&by=day"))!;
        Assert.Equal(["2026-11-29:6"], totals.Select(t => $"{t!["day"]?.GetValue<string>()}:{t["matched"]!.GetValue<long>()}"));
        JsonArray list = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/categories?{nov29}"))!["items"]!.AsArray();
        Assert.Equal(["B"], list.Select(t => t!["value"].S()));

        // "Nothing found" has no event times, so it falls in the range it was received in.
        DateTimeOffset now = api.Time.GetUtcNow();
        JsonArray recent = (await viewer.GetFromJsonAsync<JsonArray>($"/api/v1/categories/totals?{Range(now.AddHours(-1), now.AddHours(1))}"))!;
        Assert.Equal(["C:1"], recent.Select(t => $"{t!["value"]?.GetValue<string>()}:{t["matched"]!.GetValue<long>()}"));
    }

    [Fact]
    public async Task A_category_row_needs_a_name_and_a_value()
    {
        using HttpClient a = await api.IngestClient("cat-bad");
        string runId = NewRun();
        Assert.Equal(HttpStatusCode.BadRequest, (await a.PostAsJsonAsync("/ingest/categories",
            Rows.Batch(0, Rows.Category("cat-bad", runId, "", "x", 1)))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await a.PostAsJsonAsync("/ingest/categories",
            Rows.Batch(0, Rows.Category("cat-bad", runId, "exception", "", 1)))).StatusCode);
        // A value longer than the column is capped, not refused.
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/categories",
            Rows.Batch(0, Rows.Category("cat-bad", runId, "exception", new string('x', 600), 1)))).StatusCode);
        RunCategory c = await api.WithDb(db => db.RunCategories.AsNoTracking().SingleAsync(x => x.RunId == runId));
        Assert.Equal(512, c.Value.Length);
    }

    [Fact]
    public async Task Cycle_rows_make_a_cycle_run()
    {
        using HttpClient a = await api.IngestClient("cy-a");
        string runId = NewRun();
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/rows", Rows.Batch(0, Rows.Detail("cy-a", runId, "x", cycleId: "CYC1")))).StatusCode);
        Run run = await api.WithDb(db => db.Runs.AsNoTracking().FirstAsync(r => r.RunId == runId));
        Assert.Equal((RunOrigins.Cycle, "CYC1"), (run.Origin, run.CycleId));
    }

    [Fact]
    public async Task Gzip_compressed_row_batches_are_ingested()
    {
        using HttpClient a = await api.IngestClient("gz-a");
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
        Assert.Equal(80L, run.RowCount);
    }

    [Fact]
    public async Task Concurrent_row_batches_for_same_run_ingest_without_deadlock()
    {
        using HttpClient a = await api.IngestClient("conc-a");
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
        Assert.Equal(560L, run.RowCount);
    }

    [Fact]
    public async Task A_batch_does_not_wait_for_another_batch_of_the_same_run()
    {
        using HttpClient a = await api.IngestClient("wait-a");
        string runId = NewRun();
        JsonObject Batch(int request, int line) => Rows.Batch(request, Rows.Detail("wait-a", runId, "line of one run", line: line));
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/rows", Batch(0, 1))).StatusCode);
        // Request 1 stops in the middle of its COPY until the test releases the advisory lock.
        await api.WithDb(db => db.Database.ExecuteSqlAsync($"""
            CREATE FUNCTION test_hold_row() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF NEW.request = 1 THEN PERFORM pg_advisory_xact_lock(999999); END IF;
                RETURN NEW;
            END $$;
            CREATE TRIGGER tr_test_hold_row BEFORE INSERT ON row_segments FOR EACH ROW EXECUTE FUNCTION test_hold_row();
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
        Assert.Equal(3, await api.WithDb(db => Helpers.StoredRows(db, runId)));
    }

    private static Task<int> AdvisoryWaiters(FbmcpDbContext db) =>
        db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM pg_locks
            WHERE locktype = 'advisory' AND NOT granted AND database = (SELECT oid FROM pg_database WHERE datname = current_database())
            """).SingleAsync();
    private static JsonObject RunEnd(string agent, string runId, string workflow = "wf-rows", string status = "succeeded") => new()
    {
        ["run_id"] = runId,
        ["instance"] = agent,
        ["workflow"] = workflow,
        ["status"] = status,
        ["started_at"] = "2026-12-01T10:00:00Z",
        ["finished_at"] = "2026-12-01T10:00:42Z",
        ["error"] = status == "failed" ? "boom" : null,
        ["stats"] = new JsonObject { ["files"] = 2, ["filesFailed"] = 0, ["records"] = 9, ["bytes"] = 1024, ["rows"] = 7, ["rejected"] = 2, ["durationMs"] = 42000, ["rowsPerSec"] = 0.2 },
    };

    [Fact]
    public async Task A_run_is_active_from_its_first_rows_until_it_ends_or_goes_silent()
    {
        using HttpClient a = await api.IngestClient("act-a");
        using HttpClient viewer = api.PortalClient("viewer");
        string runId = NewRun();
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/rows", Rows.Batch(0, Rows.Detail("act-a", runId, "x")))).StatusCode);
        async Task<int> Active() =>
            (await viewer.GetFromJsonAsync<JsonObject>("/api/v1/runs?active=true&agentId=act-a"))!["total"]!.GetValue<int>();
        Assert.Equal(1, await Active());

        // The agent stopped: nothing since an hour ago.
        DateTimeOffset old = DateTimeOffset.UtcNow.AddHours(-1);
        await api.WithDb(db => db.Runs.Where(r => r.RunId == runId).ExecuteUpdateAsync(s => s.SetProperty(r => r.LastEventAt, old)));
        Assert.Equal(0, await Active());

        // The next rows bring it back; its end takes it out.
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/rows", Rows.Batch(1, Rows.Detail("act-a", runId, "y", line: 2)))).StatusCode);
        Assert.Equal(1, await Active());
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/runs", RunEnd("act-a", runId))).StatusCode);
        Assert.Equal(0, await Active());
    }

    [Fact]
    public async Task A_run_end_after_its_rows_finishes_the_run_and_a_repeat_changes_nothing()
    {
        using HttpClient a = await api.IngestClient("re-a");
        string runId = NewRun();
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/rows", Rows.Batch(0, Rows.Detail("re-a", runId, "x")))).StatusCode);
        for (int i = 0; i < 2; i++)
        {
            Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/runs", RunEnd("re-a", runId, status: "failed"))).StatusCode);
        }
        Run run = await api.WithDb(db => db.Runs.AsNoTracking().FirstAsync(r => r.RunId == runId));
        Assert.Equal(("failed", RunOrigins.Local, 1L), (run.Status, run.Origin, run.RowCount));
        Assert.Equal(DateTimeOffset.Parse("2026-12-01T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture), run.FirstEventAt);
        Assert.Equal(DateTimeOffset.Parse("2026-12-01T10:00:42Z", System.Globalization.CultureInfo.InvariantCulture), run.FinishedAt);

        using HttpClient viewer = api.PortalClient("viewer");
        JsonObject detail = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/runs/{runId}"))!;
        Assert.Equal("failed", detail["run"]!["status"].S());
        Assert.Equal("boom", detail["result"]!["error"].S());
        Assert.Equal(7, detail["result"]!["stats"]!["rows"]!.GetValue<long>());
    }

    [Fact]
    public async Task A_run_end_before_its_rows_creates_the_run_and_the_rows_keep_it_finished()
    {
        using HttpClient a = await api.IngestClient("re-b");
        string runId = NewRun();
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/runs", RunEnd("re-b", runId))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/rows", Rows.Batch(0, Rows.Detail("re-b", runId, "x")))).StatusCode);
        Run run = await api.WithDb(db => db.Runs.AsNoTracking().FirstAsync(r => r.RunId == runId));
        Assert.Equal(("succeeded", 1L), (run.Status, run.RowCount));
        Assert.NotNull(run.Result);
    }

    [Fact]
    public async Task A_run_end_is_refused_for_another_agents_run_and_when_malformed()
    {
        using HttpClient a = await api.IngestClient("re-c");
        using HttpClient b = await api.IngestClient("re-d");
        string runId = NewRun();
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/runs", RunEnd("re-c", runId))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await b.PostAsJsonAsync("/ingest/runs", RunEnd("re-d", runId))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await b.PostAsJsonAsync("/ingest/runs", RunEnd("re-c", NewRun()))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await a.PostAsJsonAsync("/ingest/runs", RunEnd("re-c", NewRun(), status: "running"))).StatusCode);
        JsonObject noTime = RunEnd("re-c", NewRun());
        noTime.Remove("finished_at");
        Assert.Equal(HttpStatusCode.BadRequest, (await a.PostAsJsonAsync("/ingest/runs", noTime)).StatusCode);
    }

    [Fact]
    public async Task A_run_end_never_changes_a_run_of_remote_work()
    {
        (HttpClient a, string workId) = await ClaimedWork("re-w", "wf-re-w");
        string runId = NewRun();
        var result = new JsonObject { ["status"] = "succeeded" };
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync($"/runs/{runId}/events",
            new { agentId = "re-w", workId, events = new[] { Event(1, "run.result", result) } })).StatusCode);
        Run before = await api.WithDb(db => db.Runs.AsNoTracking().FirstAsync(r => r.RunId == runId));
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/runs", RunEnd("re-w", runId, "wf-re-w", "failed"))).StatusCode);
        Run after = await api.WithDb(db => db.Runs.AsNoTracking().FirstAsync(r => r.RunId == runId));
        Assert.Equal((before.Status, before.Result, before.FinishedAt), (after.Status, after.Result, after.FinishedAt));
        Assert.Equal(RunOrigins.Work, after.Origin);
    }
}
