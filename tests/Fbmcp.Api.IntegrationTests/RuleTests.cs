// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fbmcp.Api.Core;
using Fbmcp.Api.Core.Ingest;
using Fbmcp.Api.Core.Rules;
using Fbmcp.Api.Core.Segments;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.IntegrationTests;

/// <summary>Rule rows, rule rollups, rule summaries and the rules API.</summary>
public class RuleTests(ApiFactory api) : IClassFixture<ApiFactory>
{
    private const long At10 = 1796032800000000000; // 2026-11-30T10:00:00Z
    private const long Second = 1_000_000_000;

    private static string NewRun() => Ids.NewUlid(DateTimeOffset.UtcNow);

    /// <summary>
    /// A rule row as a detail row: the first step's line, with the rule row columns as attributes. Every value is
    /// text, as fbmcp-w sends them: the step columns of steps start and end, end_ts, and a capture (amount).
    /// </summary>
    private static JsonObject RuleRow(string agent, string runId, long ts, int line, string outcome, long durationMs)
    {
        static string S(long v) => v.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return Rows.Detail(agent, runId, "PAY START " + line, terminal: "T1", line: line, ts: ts, attrs: new JsonObject
        {
            ["outcome"] = outcome,
            ["duration_ms"] = S(durationMs),
            ["end_ts"] = S(ts / 1_000_000 + durationMs),
            ["start_ms"] = "0",
            ["start_file"] = "atm.log",
            ["start_line"] = S(line),
            ["end_ms"] = S(durationMs),
            ["end_file"] = "atm.log",
            ["end_line"] = S(line + 5),
            ["start_amount"] = S(40 + line),
        });
    }

    private static (int, long)[] Buckets(params long[] ms) =>
        [.. ms.GroupBy(RuleSketch.Bucket).OrderBy(g => g.Key).Select(g => (g.Key, (long)g.Count()))];

    /// <summary>A rule segment request: the rows as segments, each with its rule statistics.</summary>
    private static byte[] RuleRequest(long request, string agent, string runId, string rule, JsonObject[] rows, RuleStat[] stats)
    {
        JsonElement[] elements = [.. rows.Select(r => JsonSerializer.SerializeToElement(r))];
        List<SegmentMeta> segments = IngestService.ToSegments(elements)!;
        SegmentMeta m = Assert.Single(segments);
        var withStats = new SegmentMeta
        {
            Terminal = m.Terminal,
            Archive = m.Archive,
            InnerArchive = m.InnerArchive,
            File = m.File,
            Rows = m.Rows,
            TimedRows = m.TimedRows,
            TsMin = m.TsMin,
            TsMax = m.TsMax,
            Attrs = m.Attrs,
            ValueSets = m.ValueSets,
            Minutes = m.Minutes,
            Numbers = m.Numbers,
            RuleStats = stats,
            RawLength = m.RawLength,
            Data = m.Data,
        };
        var header = new SegmentRequestHeader(request, runId, agent, "", "/backup", "wf-rows", 1, "cfg123", rule);
        return SegmentRequest.Write(header, [withStats]);
    }

    private static async Task<HttpStatusCode> PostSegments(HttpClient agent, byte[] body)
    {
        using var content = new ByteArrayContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/vnd.fbmcp.segments");
        using HttpResponseMessage r = await agent.PostAsync("/ingest/segments", content);
        return r.StatusCode;
    }

    [Fact]
    public async Task Rule_segments_are_kept_apart_from_match_rows_and_feed_the_rule_charts()
    {
        using HttpClient a = await api.IngestClient("rules-a");
        string runId = NewRun();
        long m0 = SegmentFormat.MinuteOf(At10), m1 = m0 + 1;
        JsonObject[] rows =
        [
            RuleRow("rules-a", runId, At10 + 10 * Second, 1, "completed", 1000),
            RuleRow("rules-a", runId, At10 + 20 * Second, 2, "completed", 3000),
            RuleRow("rules-a", runId, At10 + 90 * Second, 3, "failed", 2000),
        ];
        RuleStat[] stats =
        [
            new(m0, "completed", 2, 2, 4000, 1000, 3000, Buckets(1000, 3000)),
            new(m1, "failed", 1, 1, 2000, 2000, 2000, Buckets(2000)),
        ];
        byte[] body = RuleRequest(0, "rules-a", runId, "pay", rows, stats);
        Assert.Equal(HttpStatusCode.NoContent, await PostSegments(a, body));
        Assert.Equal(HttpStatusCode.NoContent, await PostSegments(a, body)); // A resend is not stored twice.
        // A match row of the same run, with the same request number: rule requests are numbered apart.
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/rows",
            Rows.Batch(0, Rows.Detail("rules-a", runId, "ERROR jam", terminal: "T1", ts: At10 + 30 * Second)))).StatusCode);

        // Rule rows do not count as the run's rows.
        Run run = await api.WithDb(db => db.Runs.AsNoTracking().FirstAsync(r => r.RunId == runId));
        Assert.Equal(1L, run.RowCount);

        using HttpClient viewer = api.PortalClient("viewer");
        string range = "from=2026-11-30T10:00:00Z&to=2026-11-30T10:05:00Z";
        JsonObject matchRows = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/rows?runId={runId}"))!;
        Assert.Equal(1, matchRows["total"]!.GetValue<int>());
        JsonObject ruleRows = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/rows?runId={runId}&rule=pay"))!;
        Assert.Equal(3, ruleRows["total"]!.GetValue<int>());
        Assert.Equal(("pay", ""), (ruleRows["items"]![0]!["rule"].S(), matchRows["items"]![0]!["rule"].S()));
        long ruleRowId = ruleRows["items"]![0]!["id"]!.GetValue<long>();
        Assert.Equal("pay", (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/rows/{ruleRowId}"))!["rule"].S());
        JsonObject failed = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/rows?runId={runId}&rule=pay&attrs={Uri.EscapeDataString("""{"outcome":"failed"}""")}"))!;
        Assert.Equal(1, failed["total"]!.GetValue<int>());

        JsonObject matchHist = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/rows/histogram?runId={runId}&{range}"))!;
        Assert.Equal(1, matchHist["total"]!.GetValue<long>());
        JsonObject ruleHist = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/rows/histogram?runId={runId}&rule=pay&{range}"))!;
        Assert.Equal(3, ruleHist["total"]!.GetValue<long>());
        // The step columns and end_ts are bookkeeping: no numeric rollups, not offered as numeric attributes. The
        // duration and the capture are. The range's edges (decoded) agree with the whole minutes (rollups).
        JsonArray ruleAttrs = (await viewer.GetFromJsonAsync<JsonArray>($"/api/v1/rows/attrs?runId={runId}&rule=pay&{range}"))!;
        Assert.Equal(["duration_ms", "start_amount"], ruleAttrs.Select(x => x!["attr"].S()));
        JsonArray edgeAttrs = (await viewer.GetFromJsonAsync<JsonArray>(
            $"/api/v1/rows/attrs?runId={runId}&rule=pay&from=2026-11-30T10:00:15Z&to=2026-11-30T10:05:00Z"))!;
        Assert.Equal(["duration_ms", "start_amount"], edgeAttrs.Select(x => x!["attr"].S()));
        string[] rolledUp = await api.WithDb(db => db.Database
            .SqlQueryRaw<string>("SELECT DISTINCT attr AS \"Value\" FROM row_rollup_num_1m WHERE run_id = {0}", runId)
            .ToArrayAsync());
        Assert.Equal(["duration_ms", "start_amount"], rolledUp.Order(StringComparer.Ordinal));
        JsonArray matchAttrs = (await viewer.GetFromJsonAsync<JsonArray>($"/api/v1/rows/attrs?runId={runId}&{range}"))!;
        Assert.Empty(matchAttrs);

        // A series still answers for every column: from the rollups for the duration, by decoding for a step column.
        JsonObject durSeries = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/rows/series?runId={runId}&rule=pay&{range}&attr=duration_ms"))!;
        Assert.Equal(3L, durSeries["total"]!.GetValue<long>());
        JsonObject lineSeries = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/rows/series?runId={runId}&rule=pay&{range}&attr=end_line"))!;
        Assert.Equal(3L, lineSeries["total"]!.GetValue<long>());

        // The rule histogram: one-minute buckets from the rule rollups, split by outcome.
        JsonObject hist = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/rules/histogram?runId={runId}&rule=pay&{range}&by=outcome"))!;
        Assert.Equal((60L, 5, 3L), (hist["bucketSeconds"]!.GetValue<long>(), hist["buckets"]!.GetValue<int>(), hist["total"]!.GetValue<long>()));
        JsonArray series = hist["series"]!.AsArray();
        Assert.Equal(["completed", "failed"], series.Select(s => s!["key"].S()));
        Assert.Equal([2L, 0, 0, 0, 0], series[0]!["counts"]!.AsArray().Select(c => c!.GetValue<long>()));
        Assert.Equal([0L, 1, 0, 0, 0], series[1]!["counts"]!.AsArray().Select(c => c!.GetValue<long>()));

        // Durations per bucket: percentiles from the merged sketches, within 1% and inside min and max.
        JsonObject dur = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/rules/durations?runId={runId}&rule=pay&{range}"))!;
        JsonObject p0 = dur["points"]![0]!.AsObject(), p1 = dur["points"]![1]!.AsObject();
        Assert.Equal((2L, 1000L, 2000.0, 3000L), (p0["count"]!.GetValue<long>(), p0["min"]!.GetValue<long>(), p0["avg"]!.GetValue<double>(), p0["max"]!.GetValue<long>()));
        Assert.InRange(p0["p50"]!.GetValue<long>(), 990, 1010);
        Assert.InRange(p0["p99"]!.GetValue<long>(), 2970, 3000);
        Assert.Equal((1L, 2000L, 2000L), (p1["count"]!.GetValue<long>(), p1["p50"]!.GetValue<long>(), p1["p95"]!.GetValue<long>()));
        Assert.Equal(0, dur["points"]![2]!["count"]!.GetValue<long>());
        Assert.Null(dur["points"]![2]!["p50"]);

        // A reset can empty sources under a running API (a demo re-seed truncates it). The charts read the rollups,
        // and only a terminal filter needs the source names: they still answer with the table empty.
        await api.WithDb(db => db.Database.ExecuteSqlRawAsync("TRUNCATE TABLE sources RESTART IDENTITY"));
        JsonObject durWithoutSources = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/rules/durations?runId={runId}&rule=pay&{range}"))!;
        Assert.Equal(2L, durWithoutSources["points"]![0]!["count"]!.GetValue<long>());
        JsonObject histWithoutSources = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/rules/histogram?runId={runId}&rule=pay&{range}&by=outcome"))!;
        Assert.Equal(3L, histWithoutSources["total"]!.GetValue<long>());

        Assert.Equal(HttpStatusCode.BadRequest, (await viewer.GetAsync($"/api/v1/rules/histogram?rule=pay")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await viewer.GetAsync($"/api/v1/rules/histogram?rule=pay&{range}&by=file")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await viewer.GetAsync($"/api/v1/rules/durations?rule=Bad&{range}")).StatusCode);
    }

    [Fact]
    public async Task Rule_segments_with_inconsistent_statistics_are_refused()
    {
        using HttpClient a = await api.IngestClient("rules-b");
        string runId = NewRun();
        long m0 = SegmentFormat.MinuteOf(At10);
        JsonObject[] rows = [RuleRow("rules-b", runId, At10, 1, "completed", 1000)];
        // Two instances counted for one row; a sketch that does not add up to the durations; an unknown outcome.
        Assert.Equal(HttpStatusCode.BadRequest, await PostSegments(a, RuleRequest(0, "rules-b", runId, "pay", rows,
            [new(m0, "completed", 2, 0, 0, 0, 0, [])])));
        Assert.Equal(HttpStatusCode.BadRequest, await PostSegments(a, RuleRequest(0, "rules-b", runId, "pay", rows,
            [new(m0, "completed", 1, 1, 1000, 1000, 1000, [])])));
        Assert.Equal(HttpStatusCode.BadRequest, await PostSegments(a, RuleRequest(0, "rules-b", runId, "pay", rows,
            [new(m0, "lost", 1, 0, 0, 0, 0, [])])));
        Assert.Equal(HttpStatusCode.BadRequest, await PostSegments(a, RuleRequest(0, "rules-b", runId, "Bad Name", rows, [])));
    }

    private static JsonObject Summary(string agent, string runId, string outcome, string terminal, long count, params long[] durations)
    {
        var sketch = new RuleSketch();
        foreach (long d in durations) sketch.Add(d);
        return new JsonObject
        {
            ["instance"] = agent,
            ["cycle_id"] = "",
            ["backup_dir"] = "/backup",
            ["workflow"] = "wf-rows",
            ["workflow_revision"] = 1,
            ["config_hash"] = "cfg123",
            ["run_id"] = runId,
            ["rule"] = "pay",
            ["outcome"] = outcome,
            ["terminal"] = terminal,
            ["day"] = "2026-11-30",
            ["count"] = count,
            ["dur_count"] = durations.Length,
            ["dur_sum_ms"] = durations.Sum(),
            ["dur_min_ms"] = durations.Length > 0 ? durations.Min() : null,
            ["dur_max_ms"] = durations.Length > 0 ? durations.Max() : null,
            ["dur_sketch"] = durations.Length > 0 ? sketch.ToJson() : null,
            ["first_ts"] = At10,
            ["last_ts"] = At10 + 600 * Second,
        };
    }

    [Fact]
    public async Task Rule_summaries_add_up_to_totals_with_merged_percentiles()
    {
        using HttpClient a = await api.IngestClient("rules-c");
        string runId = NewRun();
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/rules", Rows.Batch(0,
            Summary("rules-c", runId, "completed", "T1", 2, 1000, 3000),
            Summary("rules-c", runId, "failed", "T2", 1, 2000),
            Summary("rules-c", runId, "timeout", "T2", 4)))).StatusCode);
        // A resend replaces, it does not add.
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/rules", Rows.Batch(1,
            Summary("rules-c", runId, "timeout", "T2", 4)))).StatusCode);
        // A row whose sketch does not match its durations makes the request invalid.
        JsonObject bad = Summary("rules-c", runId, "completed", "T1", 1, 5);
        bad["dur_count"] = 2;
        Assert.Equal(HttpStatusCode.BadRequest, (await a.PostAsJsonAsync("/ingest/rules", Rows.Batch(2, bad))).StatusCode);

        using HttpClient viewer = api.PortalClient("viewer");
        JsonArray all = (await viewer.GetFromJsonAsync<JsonArray>($"/api/v1/rules/totals?runId={runId}"))!;
        JsonObject t = Assert.Single(all)!.AsObject();
        Assert.Equal(("pay", 7L, 1), (t["rule"].S(), t["count"]!.GetValue<long>(), t["runs"]!.GetValue<int>()));
        JsonObject d = t["durations"]!.AsObject();
        Assert.Equal((3L, 1000L, 2000.0, 3000L), (d["count"]!.GetValue<long>(), d["min"]!.GetValue<long>(), d["avg"]!.GetValue<double>(), d["max"]!.GetValue<long>()));
        Assert.InRange(d["p50"]!.GetValue<long>(), 1980, 2020);
        Assert.InRange(d["p99"]!.GetValue<long>(), 2970, 3000);

        JsonArray byOutcome = (await viewer.GetFromJsonAsync<JsonArray>($"/api/v1/rules/totals?runId={runId}&by=outcome"))!;
        Assert.Equal(["completed:2", "failed:1", "timeout:4"], byOutcome.Select(x => $"{x!["outcome"].S()}:{x["count"]}"));
        Assert.Null(byOutcome[2]!["durations"]!["p50"]);

        JsonArray byTerminalDay = (await viewer.GetFromJsonAsync<JsonArray>($"/api/v1/rules/totals?runId={runId}&by=terminal,day&outcome=failed"))!;
        JsonObject only = Assert.Single(byTerminalDay)!.AsObject();
        Assert.Equal(("T2", "2026-11-30", 1L), (only["terminal"].S(), only["day"].S(), only["count"]!.GetValue<long>()));

        // Without by=workflow the rows carry no workflow; with it, every row names its workflow.
        Assert.Null(t["workflow"]);
        JsonArray byWorkflow = (await viewer.GetFromJsonAsync<JsonArray>($"/api/v1/rules/totals?runId={runId}&by=workflow,outcome"))!;
        Assert.Equal(3, byWorkflow.Count);
        Assert.All(byWorkflow, x => Assert.False(string.IsNullOrEmpty(x!["workflow"].S())));

        JsonArray outside = (await viewer.GetFromJsonAsync<JsonArray>($"/api/v1/rules/totals?runId={runId}&from=2026-12-01T00:00:00Z"))!;
        Assert.Empty(outside);
        Assert.Equal(HttpStatusCode.BadRequest, (await viewer.GetAsync("/api/v1/rules/totals?by=file")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await viewer.GetAsync("/api/v1/rules/totals?outcome=lost")).StatusCode);
    }

    [Fact]
    public async Task The_run_result_stores_rule_summaries_and_the_rules_list_reads_the_config()
    {
        const string agent = "rules-d", workflow = "wf-rules";
        HttpClient a = await api.AgentClient(agent);
        JsonObject config = Helpers.Workflow(workflow);
        config["schemaVersion"] = 10;
        config["rules"] = JsonNode.Parse("""
            { "entries": [
              { "name": "pay", "kind": "sequence", "description": "A payment", "within": "5m",
                "steps": [ { "name": "start", "filter": { "contains": "S" } }, { "filter": { "contains": "X" }, "mode": "forbidden" },
                           { "name": "end", "filter": { "contains": "E" } } ] },
              { "name": "door", "kind": "duration", "steps": [ { "filter": { "contains": "D" } }, { "filter": { "contains": "C" } } ] } ] }
            """);
        using (var req = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/workflows/{workflow}/config") { Content = JsonContent.Create(new { config }) })
        {
            req.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
            using HttpClient admin = api.PortalClient("admin");
            using HttpResponseMessage put = await admin.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        }
        await Helpers.Register(a, agent, "s", workflow);
        string workId = (await Helpers.CreateWork(api.PortalClient("operator"), workflow))["workId"].S();
        await Helpers.Poll(a, agent);
        Assert.Equal(HttpStatusCode.OK, (await Helpers.Claim(a, agent, workId)).Status);

        string runId = NewRun();
        var result = new JsonObject
        {
            ["runId"] = runId,
            ["status"] = "succeeded",
            ["revision"] = 1,
            ["configHash"] = "h1",
            ["instanceId"] = agent,
            ["rules"] = new JsonObject
            {
                ["summary"] = new JsonArray(
                    new JsonObject
                    {
                        ["rule"] = "pay",
                        ["outcome"] = "completed",
                        ["terminal"] = "T1",
                        ["day"] = "2026-11-30",
                        ["count"] = 1,
                        ["durCount"] = 1,
                        ["durSumMs"] = 5000,
                        ["durMinMs"] = 5000,
                        ["durMaxMs"] = 5000,
                        ["durSketch"] = new JsonObject { ["b"] = new JsonArray(430), ["n"] = new JsonArray(1) },
                        ["firstTs"] = At10,
                        ["lastTs"] = At10,
                    },
                    new JsonObject { ["rule"] = "pay", ["outcome"] = "lost", ["count"] = 1 }), // Skipped.
            },
        };
        object events = new
        {
            agentId = agent,
            workId,
            events = new[] { new { seq = 1L, type = "run.result", time = DateTimeOffset.UtcNow, data = result } },
        };
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync($"/runs/{runId}/events", events)).StatusCode);

        RunRuleSummary s = await api.WithDb(db => db.RunRuleSummaries.AsNoTracking().SingleAsync(x => x.RunId == runId));
        Assert.Equal((workflow, "pay", "completed", 5000L, """{"b":[430],"n":[1]}"""), (s.Workflow, s.Rule, s.Outcome, s.DurMaxMs!.Value, s.Sketch?.Replace(" ", "", StringComparison.Ordinal)));

        using HttpClient viewer = api.PortalClient("viewer");
        JsonArray rules = (await viewer.GetFromJsonAsync<JsonArray>($"/api/v1/rules?workflow={workflow}"))!;
        Assert.Equal(["pay", "door"], rules.Select(r => r!["name"].S()));
        JsonObject pay = rules[0]!.AsObject();
        Assert.Equal(("sequence", "A payment", "5m", true, true),
            (pay["kind"].S(), pay["description"].S(), pay["within"].S(), pay["inConfig"]!.GetValue<bool>(), pay["hasResults"]!.GetValue<bool>()));
        Assert.Equal(["start:required", "step2:forbidden", "end:required"],
            pay["steps"]!.AsArray().Select(x => $"{x!["name"].S()}:{x["mode"].S()}"));
        JsonObject door = rules[1]!.AsObject();
        Assert.Equal(("duration", false), (door["kind"].S(), door["hasResults"]!.GetValue<bool>()));
    }

    private static JsonObject OverviewSummary(string agent, string runId, string workflow, string outcome, string terminal, long count,
        string day, long firstTs, params long[] durations)
    {
        JsonObject s = Summary(agent, runId, outcome, terminal, count, durations);
        s["workflow"] = workflow;
        s["day"] = day;
        s["first_ts"] = firstTs;
        s["last_ts"] = firstTs + 600 * Second;
        return s;
    }

    [Fact]
    public async Task The_overview_gives_the_last_24_hours_terminals_and_rule_numbers_of_a_workflow()
    {
        const string agent = "ov-rules", workflow = "wf-ov-rules";
        using HttpClient a = await api.AgentClient(agent);
        JsonObject config = Helpers.Workflow(workflow);
        config["schemaVersion"] = 10;
        config["rules"] = JsonNode.Parse("""
            { "entries": [ { "name": "pay", "kind": "sequence", "steps": [ { "name": "start", "filter": { "contains": "S" } }, { "name": "end", "filter": { "contains": "E" } } ] } ] }
            """);
        using (var req = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/workflows/{workflow}/config") { Content = JsonContent.Create(new { config }) })
        {
            req.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
            using HttpClient admin = api.PortalClient("admin");
            using HttpResponseMessage put = await admin.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        }
        await Helpers.Register(a, agent, "s", workflow);
        string runId = NewRun();
        JsonObject Row(string terminal, int line, long ts)
        {
            JsonObject r = Rows.Detail(agent, runId, "x", terminal: terminal, line: line, ts: ts);
            r["workflow"] = workflow;
            return r;
        }
        // Three rows in the 24 hours before 2026-11-30T12:00:00Z, one two days earlier.
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/rows", Rows.Batch(0,
            Row("T1", 1, At10), Row("T1", 2, At10 + 60 * Second), Row("T2", 3, At10 + 120 * Second), Row("T1", 4, At10 - 2 * 86400 * Second)))).StatusCode);
        // Rule summaries: the last 24 hours (completed 2, failed 1, timeout 4) and a baseline day (10 completed).
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/rules", Rows.Batch(0,
            OverviewSummary(agent, runId, workflow, "completed", "T1", 2, "2026-11-30", At10, 1000, 3000),
            OverviewSummary(agent, runId, workflow, "failed", "T2", 1, "2026-11-30", At10, 2000),
            OverviewSummary(agent, runId, workflow, "timeout", "T2", 4, "2026-11-30", At10),
            OverviewSummary(agent, runId, workflow, "completed", "T1", 10, "2026-11-28", At10 - 2 * 86400 * Second, 500, 500, 500, 500, 500, 500, 500, 500, 500, 500)))).StatusCode);

        using HttpClient viewer = api.PortalClient("viewer");
        JsonObject overview = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/overview?at=2026-11-30T12:00:00Z&workflow={workflow}"))!;
        JsonObject wf = Assert.Single(overview["workflows"]!.AsArray())!.AsObject();
        Assert.Equal(3, wf["last24h"]!.GetValue<long>());
        Assert.Equal(["T1:2", "T2:1"], wf["terminals24h"]!.AsArray().Select(t => $"{t!["terminal"].S()}:{t["count"]}"));

        JsonObject pay = Assert.Single(wf["rules"]!.AsArray())!.AsObject();
        Assert.Equal(("pay", "sequence"), (pay["rule"].S(), pay["kind"].S()));
        JsonObject day = pay["last24h"]!.AsObject();
        Assert.Equal((7L, 2L, 5L, 1L, 3L), (day["count"]!.GetValue<long>(), day["completed"]!.GetValue<long>(), day["failures"]!.GetValue<long>(),
            day["failed"]!.GetValue<long>(), day["timed"]!.GetValue<long>()));
        Assert.InRange(day["p95"]!.GetValue<long>(), 2900, 3000);
        JsonObject baseline = pay["baseline"]!.AsObject();
        Assert.Equal((10L, 10L, 0L, 10L), (baseline["count"]!.GetValue<long>(), baseline["completed"]!.GetValue<long>(),
            baseline["failures"]!.GetValue<long>(), baseline["timed"]!.GetValue<long>()));
        Assert.InRange(baseline["p95"]!.GetValue<long>(), 490, 510);
    }
}
