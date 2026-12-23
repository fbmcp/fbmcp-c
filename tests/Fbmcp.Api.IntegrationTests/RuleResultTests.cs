// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fbmcp.Api.Core;
using Fbmcp.Api.Core.Dedupe;
using Fbmcp.Api.Core.Ingest;
using Fbmcp.Api.Core.Segments;

namespace Fbmcp.Api.IntegrationTests;

/// <summary>A rule's results, condition rules and the record filters (docs/features/rules.md, docs/features/row-queries.md).</summary>
public class RuleResultTests(ApiFactory api) : IClassFixture<ApiFactory>
{
    private static readonly DateTimeOffset June1 = new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);

    private const string Quiet = """
        { "name": "quiet", "field": "occupancy", "by": "property", "start": { "op": "below", "value": 40 }, "end": { "op": "above", "value": 70 },
          "display": { "question": "When were we quiet?", "caseOne": "quiet period", "caseMany": "quiet periods",
                       "outcomes": { "completed": { "label": "Quiet", "tone": "bad" } },
                       "impact": { "label": "Room revenue", "field": "revenue", "lastYear": true } } }
        """;

    private static int _last;

    /// <summary>A new name per case of a theory: they share one database.</summary>
    private static string Unique(string name) => name + "-" + Interlocked.Increment(ref _last).ToString(CultureInfo.InvariantCulture);

    private async Task<string> Put(string workflow, string rules, string? etag = null)
    {
        JsonObject config = Helpers.Workflow(workflow);
        config["rules"] = JsonNode.Parse(rules);
        config["dataset"] = new JsonObject
        {
            ["shape"] = "events",
            ["fields"] = new JsonObject { ["property"] = "dimension", ["occupancy"] = "measure", ["revenue"] = "measure", ["guest"] = "personal" },
        };
        using HttpClient op = api.PortalClient("operator");
        using var req = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/workflows/{workflow}/config") { Content = JsonContent.Create(new { config }) };
        if (etag is null) req.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
        else req.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag));
        using HttpResponseMessage r = await op.SendAsync(req);
        Assert.True(r.StatusCode == HttpStatusCode.OK, await r.Content.ReadAsStringAsync());
        return r.Headers.ETag!.Tag;
    }

    /// <summary>Two hotels, one row a day: CITY is quiet on days 2-4 of June, RESORT from day 6 to the end of the data.</summary>
    private async Task Ingest(string agent, string workflow)
    {
        double[] city = [80, 30, 50, 20, 90, 80, 80, 80], resort = [80, 80, 80, 80, 80, 30, 20, 10];
        using HttpClient a = await api.IngestClient(agent, workflow);
        string runId = Ids.NewUlid(DateTimeOffset.UtcNow);
        var rows = new List<JsonObject>();
        for (int d = 0; d < city.Length; d++)
        {
            foreach ((string property, double value) in new[] { ("CITY", city[d]), ("RESORT", resort[d]) })
            {
                JsonObject row = Rows.Detail(agent, runId, $"{property},{value}", terminal: "PMS", line: rows.Count + 1,
                    ts: June1.AddDays(d).ToUnixTimeMilliseconds() * 1_000_000, attrs: new JsonObject
                    {
                        ["property"] = property, ["occupancy"] = value.ToString(CultureInfo.InvariantCulture),
                        ["revenue"] = (value * 10).ToString(CultureInfo.InvariantCulture), ["guest"] = "Ann",
                    });
                if (property == "CITY" && d == 0) row["note"] = "Late checkout";
                row["workflow"] = workflow;
                rows.Add(row);
            }
        }
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/rows", Rows.Batch(0, [.. rows]))).StatusCode);
    }

    [Fact]
    public async Task A_condition_rule_covers_the_stored_rows_at_once_and_follows_its_config()
    {
        const string wf = "wf-quiet";
        string etag = await Put(wf, $$"""{ "conditions": [ {{Quiet}} ] }""");
        await Ingest("rr-quiet", wf);
        using HttpClient viewer = api.PortalClient("viewer");

        JsonObject rule = (await viewer.GetFromJsonAsync<JsonArray>($"/api/v1/rules?workflow={wf}"))!.Single()!.AsObject();
        Assert.Equal(("condition", "When were we quiet?", "periods", true),
            (rule["kind"].S(), rule["display"]!["question"].S(), rule["display"]!["layout"].S(), rule["display"]!["caseIsProblem"]!.GetValue<bool>()));

        JsonObject r = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/rules/results?workflow={wf}&rule=quiet"))!;
        Assert.Equal(2, r["total"]!["cases"]!.GetValue<int>());
        JsonObject city = r["groups"]!.AsArray().Single(g => g!["key"].S() == "CITY")!.AsObject();
        Assert.Equal((3, 8), (city["caseBuckets"]!.GetValue<int>(), city["watchedBuckets"]!.GetValue<int>()));
        Assert.Equal(1000, city["impact"]!["sum"]!.GetValue<double>());
        Assert.Null(city["impact"]!["before"]); // No data last year: nothing to compare with.
        Assert.Equal(["completed", "open"], r["items"]!.AsArray().OrderBy(i => i!["group"].S()).Select(i => i!["outcome"].S()));

        // A range that starts inside a case still finds it, and counts only the time inside.
        JsonObject part = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/rules/results?workflow={wf}&rule=quiet&from=2026-06-04T00:00:00Z&to=2026-06-05T00:00:00Z"))!;
        Assert.Equal((1, 86_400_000L), (part["total"]!["cases"]!.GetValue<int>(), part["total"]!["totalMs"]!.GetValue<long>()));
        string filter = Uri.EscapeDataString("""[{"field":"property","op":"eq","value":"CITY"}]""");
        JsonObject one = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/rules/results?workflow={wf}&rule=quiet&filters={filter}"))!;
        Assert.Equal((1, 8), (one["total"]!["cases"]!.GetValue<int>(), one["total"]!["watchedBuckets"]!.GetValue<int>()));
        string unknown = Uri.EscapeDataString("""[{"field":"channel","op":"eq","value":"x"}]""");
        Assert.Equal(HttpStatusCode.BadRequest, (await viewer.GetAsync($"/api/v1/rules/results?workflow={wf}&rule=quiet&filters={unknown}")).StatusCode);

        // The same totals reach what already reads rules, and the bad cases are counted.
        JsonArray totals = (await viewer.GetFromJsonAsync<JsonArray>($"/api/v1/rules/totals?workflow={wf}&by=outcome"))!;
        Assert.Equal(["completed", "open"], totals.Select(t => t!["outcome"].S()));
        JsonObject overview = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/overview?workflow={wf}&at=2026-06-04T12:00:00Z"))!;
        JsonObject day = overview["workflows"]![0]!["rules"]![0]!["last24h"]!.AsObject();
        Assert.Equal((1L, 86_400_000L), (day["failures"]!.GetValue<long>(), day["badMs"]!.GetValue<long>()));
        JsonObject report = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/reports?workflow={wf}&from=2026-06-05&to=2026-06-08&compareFrom=2026-06-01&compareTo=2026-06-01"))!;
        JsonNode? issue = report["issues"]!.AsArray().SingleOrDefault(i => i!["kind"].S() == "rule_time");
        Assert.True(issue is null || issue["detail"].S().Contains("quiet period", StringComparison.Ordinal));

        // A changed limit is another question, without new rows: neither the server nor the browser may answer from memory.
        using HttpResponseMessage before = await viewer.GetAsync($"/api/v1/rules/results?workflow={wf}&rule=quiet");
        await Put(wf, $$"""{ "conditions": [ {{Quiet.Replace("\"value\": 40", "\"value\": 5", StringComparison.Ordinal)}} ] }""", etag);
        using var again = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/rules/results?workflow={wf}&rule=quiet");
        again.Headers.IfNoneMatch.Add(before.Headers.ETag!);
        using HttpResponseMessage after = await viewer.SendAsync(again);
        Assert.Equal(HttpStatusCode.OK, after.StatusCode);
        Assert.Equal(0, (await after.Content.ReadFromJsonAsync<JsonObject>())!["total"]!["cases"]!.GetValue<int>());
    }

    [Fact]
    public async Task A_condition_rule_can_be_tried_before_it_is_saved_by_operators_only()
    {
        const string wf = "wf-preview";
        await Put(wf, "{}");
        await Ingest("rr-preview", wf);
        JsonObject Body(string condition) => new() { ["workflow"] = wf, ["condition"] = JsonNode.Parse(condition) };

        using HttpClient op = api.PortalClient("operator");
        using HttpResponseMessage ok = await op.PostAsJsonAsync("/api/v1/rules/preview", Body(Quiet));
        Assert.True(ok.StatusCode == HttpStatusCode.OK, await ok.Content.ReadAsStringAsync());
        JsonObject preview = (await ok.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal((2, "quiet periods"), (preview["result"]!["total"]!["cases"]!.GetValue<int>(), preview["rule"]!["display"]!["caseMany"].S()));
        Assert.Empty((await op.GetFromJsonAsync<JsonArray>($"/api/v1/rules?workflow={wf}"))!);

        Assert.Equal(HttpStatusCode.BadRequest, (await op.PostAsJsonAsync("/api/v1/rules/preview", Body("""{ "name": "x" }"""))).StatusCode);
        string personal = Quiet.Replace("\"by\": \"property\"", "\"by\": \"guest\"", StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.BadRequest, (await op.PostAsJsonAsync("/api/v1/rules/preview", Body(personal))).StatusCode);
        using HttpClient viewer = api.PortalClient("viewer");
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync("/api/v1/rules/preview", Body(Quiet))).StatusCode);
    }

    /// <summary>An outage as fbmcp-w sends it. An open one has no end and no duration, only its length so far.</summary>
    private static async Task PostOutages(HttpClient a, string agent, string wf, string runId, long request,
        params (int Line, double AtHour, double Hours, bool Open)[] outages)
    {
        static string S(double v) => ((long)v).ToString(CultureInfo.InvariantCulture);
        JsonElement[] rows = [.. outages.Select(o => JsonSerializer.SerializeToElement(Rows.Detail(agent, runId, "OUT_OF_SERVICE", terminal: "T1",
            line: o.Line, ts: June1.AddHours(o.AtHour).ToUnixTimeMilliseconds() * 1_000_000, attrs: new JsonObject
            {
                ["outcome"] = o.Open ? "open" : "completed", ["duration_ms"] = o.Open ? null : S(o.Hours * 3_600_000),
                ["open_ms"] = o.Open ? S(o.Hours * 3_600_000) : null, ["end_ts"] = o.Open ? null : S(June1.AddHours(o.AtHour + o.Hours).ToUnixTimeMilliseconds()),
                ["down_ms"] = "0", ["down_file"] = "atm.log", ["down_line"] = S(o.Line), ["down_reason"] = "door",
            })))];
        List<SegmentMeta> segments = IngestService.ToSegments(rows)!;
        foreach (SegmentMeta m in segments) m.RuleStats = RuleTotals.StatsOf(m);
        using var content = new ByteArrayContent(SegmentRequest.Write(new SegmentRequestHeader(request, runId, agent, "", "/backup", wf, 1, "cfg", "outage"), segments));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/vnd.fbmcp.segments");
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsync("/ingest/segments", content)).StatusCode);
    }

    [Fact]
    public async Task An_event_rule_gives_the_same_answer_shape_and_an_open_outage_counts_as_at_least_its_length()
    {
        const string wf = "wf-outage";
        await Put(wf, """
            { "entries": [ { "name": "outage", "kind": "duration", "reportOpen": true,
                "steps": [ { "name": "down", "filter": { "contains": "OUT" } }, { "name": "up", "filter": { "contains": "IN" } } ],
                "capture": [ { "step": "down", "attr": "reason" } ],
                "display": { "question": "When were terminals out of service?", "caseOne": "outage", "caseMany": "outages", "splitBy": "terminal",
                             "outcomes": { "completed": { "label": "Out of service", "tone": "bad" } } } } ] }
            """);
        using HttpClient a = await api.IngestClient("rr-outage", wf);
        await PostOutages(a, "rr-outage", wf, Ids.NewUlid(DateTimeOffset.UtcNow), 0, (1, 10, 2, false), (2, 20, 5, true));

        using HttpClient viewer = api.PortalClient("viewer");
        JsonObject r = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/rules/results?workflow={wf}&rule=outage"))!;
        Assert.Equal((2, 7L * 3_600_000), (r["total"]!["cases"]!.GetValue<int>(), r["total"]!["badMs"]!.GetValue<long>()));
        Assert.Equal(("open", "door", "T1"), (r["items"]![0]!["outcome"].S(), r["items"]![0]!["values"]!["down_reason"].S(), r["items"]![0]!["group"].S()));
        long rowId = r["items"]![0]!["rowId"]!.GetValue<long>();
        Assert.Equal("outage", (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/rows/{rowId}"))!["rule"].S());
        Assert.Equal(HttpStatusCode.NotFound, (await viewer.GetAsync($"/api/v1/rules/results?workflow={wf}&rule=other")).StatusCode);
        string door = Uri.EscapeDataString("""[{"field":"down_reason","op":"neq","value":"door"}]""");
        Assert.Equal(0, (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/rules/results?workflow={wf}&rule=outage&filters={door}"))!["total"]!["cases"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("""[{"field":"occupancy","op":"range","max":30}]""", 5)]
    [InlineData("""[{"field":"property","op":"neq","value":"CITY"}]""", 8)]
    [InlineData("""[{"field":"note","op":"contains","value":"CHECKOUT"}]""", 1)]
    [InlineData("""[{"field":"note","op":"isNull"}]""", 15)]
    [InlineData("""[{"field":"note","op":"notNull"}]""", 1)]
    [InlineData("""[{"field":"property","op":"in","values":["CITY","OTHER"]},{"field":"occupancy","op":"range","min":80}]""", 5)]
    [InlineData("""[{"field":"@source","op":"contains","value":"pm"}]""", 16)]
    [InlineData("""[{"field":"@source","op":"neq","value":"PMS"}]""", 0)]
    public async Task Records_charts_and_queries_agree_on_every_filter(string filters, int expected)
    {
        string wf = Unique("wf-filters");
        await Put(wf, "{}");
        await Ingest(Unique("rr-filters"), wf);
        using HttpClient viewer = api.PortalClient("viewer");
        string q = $"workflow={wf}&filters={Uri.EscapeDataString(filters)}";
        JsonObject rows = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/rows?{q}&pageSize=100"))!;
        Assert.Equal((expected, expected), (rows["total"]!.GetValue<int>(), rows["items"]!.AsArray().Count));
        JsonObject histogram = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/rows/histogram?{q}&from=2026-06-01T00:00:00Z&to=2026-06-20T00:00:00Z"))!;
        Assert.Equal(expected, histogram["total"]!.GetValue<int>());
        JsonObject body = new() { ["workflow"] = wf, ["filters"] = JsonNode.Parse(filters) };
        JsonObject query = (await (await viewer.PostAsJsonAsync("/api/v1/query", body)).Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal(expected, query["totalRows"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("""{"field":"a"}""")]
    [InlineData("not json")]
    [InlineData("""[{"field":"a","op":"near","value":"x"}]""")]
    [InlineData("""[{"field":"@time","op":"eq","value":"x"}]""")]
    [InlineData("""[{"field":"a","op":"eq","value":"x","workflow":"other"}]""")]
    [InlineData("""[{"field":"guest","op":"eq","value":"Ann"}]""")]
    public async Task A_filter_that_cannot_be_used_is_refused_never_dropped(string filters)
    {
        string wf = Unique("wf-bad-filters");
        await Put(wf, "{}");
        using HttpClient viewer = api.PortalClient("viewer");
        Assert.Equal(HttpStatusCode.BadRequest, (await viewer.GetAsync($"/api/v1/rows?workflow={wf}&filters={Uri.EscapeDataString(filters)}")).StatusCode);
    }
}
