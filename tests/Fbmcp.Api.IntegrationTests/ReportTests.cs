// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Fbmcp.Api.Core;

namespace Fbmcp.Api.IntegrationTests;

/// <summary>GET /api/v1/reports over summaries, categories and rule summaries.</summary>
public class ReportTests(ApiFactory api) : IClassFixture<ApiFactory>
{

    private static string NewRun() => Ids.NewUlid(DateTimeOffset.UtcNow);

    private static JsonObject Summary(string Wf, string runId, string terminal, string day, long matched)
    {
        JsonObject s = Rows.Summary($"{Wf}-a", runId, terminal, matched);
        s["workflow"] = Wf;
        s["day"] = day;
        s["first_ts"] = $"{day}T08:00:00Z";
        s["last_ts"] = $"{day}T09:00:00Z";
        return s;
    }

    private static JsonObject Category(string Wf, string runId, string value, string day, long matched)
    {
        JsonObject c = Rows.Category($"{Wf}-a", runId, "symptom", value, matched, day);
        c["workflow"] = Wf;
        c["first_ts"] = $"{day}T08:00:00Z";
        c["last_ts"] = $"{day}T09:00:00Z";
        return c;
    }

    private static JsonObject RuleSummary(string Wf, string runId, string outcome, string terminal, string day, long count) => new()
    {
        ["instance"] = $"{Wf}-a",
        ["cycle_id"] = "",
        ["backup_dir"] = "/backup",
        ["workflow"] = Wf,
        ["workflow_revision"] = 1,
        ["config_hash"] = "cfg123",
        ["run_id"] = runId,
        ["rule"] = "pay",
        ["outcome"] = outcome,
        ["terminal"] = terminal,
        ["day"] = day,
        ["count"] = count,
        ["dur_count"] = 0,
        ["dur_sum_ms"] = 0,
        ["dur_min_ms"] = null,
        ["dur_max_ms"] = null,
        ["dur_sketch"] = null,
        ["first_ts"] = DateTimeOffset.Parse($"{day}T08:00:00Z", System.Globalization.CultureInfo.InvariantCulture).ToUnixTimeMilliseconds() * 1_000_000,
        ["last_ts"] = DateTimeOffset.Parse($"{day}T09:00:00Z", System.Globalization.CultureInfo.InvariantCulture).ToUnixTimeMilliseconds() * 1_000_000,
    };

    /// <summary>
    /// Comparison week (16-22 Nov): T1 10 a day on three days, T2 2 once. Report week (23-29 Nov): T1 10, 10, then 900
    /// on the 25th; T2 1; T3 5; nothing from the 26th on. Each run's rows go in their own requests.
    /// </summary>
    private async Task Seed(string wf, string agent)
    {
        using HttpClient a = await api.IngestClient(agent, wf);
        await Helpers.CreateWorkflow(api, wf);
        string before = NewRun(), now = NewRun();
        long request = 0;
        async Task Post(string path, params JsonObject[] rows)
        {
            HttpResponseMessage res = await a.PostAsJsonAsync(path, Rows.Batch(request++, rows));
            Assert.True(res.StatusCode == HttpStatusCode.NoContent, $"{path}: {res.StatusCode} {await res.Content.ReadAsStringAsync()}");
        }
        await Post("/ingest/summaries", Summary(wf, before, "T1", "2026-11-16", 10), Summary(wf, before, "T1", "2026-11-17", 10),
            Summary(wf, before, "T1", "2026-11-18", 10), Summary(wf, before, "T2", "2026-11-16", 2));
        await Post("/ingest/summaries", Summary(wf, now, "T1", "2026-11-23", 10), Summary(wf, now, "T1", "2026-11-24", 10),
            Summary(wf, now, "T1", "2026-11-25", 900), Summary(wf, now, "T2", "2026-11-23", 1), Summary(wf, now, "T3", "2026-11-25", 5));
        await Post("/ingest/categories", Category(wf, before, "jam", "2026-11-16", 5));
        await Post("/ingest/categories", Category(wf, now, "jam", "2026-11-25", 900), Category(wf, now, "card", "2026-11-23", 20));
        await Post("/ingest/rules", RuleSummary(wf, before, "completed", "T1", "2026-11-17", 38), RuleSummary(wf, before, "failed", "T1", "2026-11-17", 2));
        await Post("/ingest/rules", RuleSummary(wf, now, "completed", "T1", "2026-11-25", 10), RuleSummary(wf, now, "failed", "T1", "2026-11-25", 30));
    }

    [Fact]
    public async Task A_report_goes_from_summary_to_periods_issues_terminals_and_charts()
    {
        const string Wf = "wf-rep";
        await Seed(Wf, $"{Wf}-a");
        using HttpClient viewer = api.PortalClient("viewer");
        JsonObject r = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/reports?workflow={Wf}&from=2026-11-23&to=2026-11-29"))!;

        // The comparison range defaults to the 7 days before; a week is reported per day.
        JsonObject range = r["range"]!.AsObject();
        Assert.Equal(("2026-11-16", "2026-11-22", "day", 7), (range["compareFrom"].S(), range["compareTo"].S(), range["granularity"].S(), range["days"]!.GetValue<int>()));

        JsonObject summary = r["summary"]!.AsObject();
        Assert.Equal(926, summary["current"]!["matched"]!.GetValue<long>());
        Assert.Equal(3, summary["current"]!["daysWithData"]!.GetValue<int>());
        Assert.Equal(32, summary["previous"]!["matched"]!.GetValue<long>());
        Assert.Equal(2793.75, summary["changePct"]!.GetValue<double>()); // 308.67 a day against 10.67
        Assert.Equal(30, summary["rules"]!["failures"]!.GetValue<long>());

        JsonObject coverage = r["coverage"]!.AsObject();
        Assert.Equal(4, coverage["missingDayCount"]!.GetValue<int>());
        Assert.Equal(["2026-11-26:2026-11-29"], coverage["missingDays"]!.AsArray().Select(d => $"{d!["from"].S()}:{d["to"].S()}"));
        Assert.Equal(3, coverage["terminalsChecked"]!.GetValue<int>());

        JsonArray periods = r["periods"]!.AsArray();
        Assert.Equal(7, periods.Count);
        Assert.Equal(["2026-11-25"], periods.Where(p => p!["worst"]!.GetValue<bool>()).Select(p => p!["label"].S()));
        Assert.Equal(["2026-11-24"], periods.Where(p => p!["best"]!.GetValue<bool>()).Select(p => p!["label"].S()));
        Assert.Equal(0, periods[4]!["counts"]!["daysWithData"]!.GetValue<int>());

        JsonObject drill = r["drillDown"]!.AsObject();
        Assert.True(drill["finerNeedsRows"]!.GetValue<bool>());
        Assert.Empty(drill["parts"]!.AsArray());
        Assert.Equal("2026-11-25", drill["worstDay"].S());
        Assert.Equal("T1", drill["topTerminals"]![0]!["terminal"].S());
        Assert.Equal("jam", drill["topCategories"]![0]!["value"].S());

        string[] kinds = [.. r["issues"]!.AsArray().Select(i => $"{i!["kind"].S()}:{i["subject"].S()}")];
        Assert.Equal(["workflow_events:wf-rep", "terminal_spike:T1", "rule_failures:pay", "category_growth:symptom: jam", "missing_days:wf-rep"], kinds);
        Assert.Equal(kinds.Length, summary["issues"]!.GetValue<int>());

        JsonObject terminals = r["terminals"]!.AsObject();
        // Three terminals: the worst list takes at most half (two), so the third is the best.
        Assert.Equal(["T1", "T3"], terminals["worst"]!.AsArray().Select(t => t!["terminal"].S()));
        Assert.Equal(["T2"], terminals["best"]!.AsArray().Select(t => t!["terminal"].S()));
        Assert.Equal(30, terminals["worst"]![0]!["ruleFailures"]!.GetValue<long>());

        JsonArray charts = r["charts"]!.AsArray();
        JsonObject perDay = charts.Single(c => c!["id"].S() == "matches-over-time")!.AsObject();
        Assert.Equal(7, perDay["x"]!.AsArray().Count);
        JsonObject facts = perDay["series"]![0]!["facts"]!.AsObject();
        Assert.Equal(("2026-11-25", 905d), (facts["peak"]!["x"].S(), facts["peak"]!["value"]!.GetValue<double>()));
        Assert.Null(perDay["series"]![0]!["values"]![4]); // no data on the 27th: a gap, not a zero
        Assert.Contains(charts, c => c!["id"].S() == "categories-over-time");
        Assert.Contains(charts, c => c!["id"].S() == "rule-outcomes:wf-rep:pay");
        Assert.Contains(charts, c => c!["id"].S() == "terminals-worst");
    }

    [Fact]
    public async Task Weeks_and_bad_queries()
    {
        const string Wf = "wf-rep-w";
        await Seed(Wf, $"{Wf}-a");
        using HttpClient viewer = api.PortalClient("viewer");
        JsonObject r = (await viewer.GetFromJsonAsync<JsonObject>(
            $"/api/v1/reports?workflow={Wf}&from=2026-11-16&to=2026-11-29&granularity=week&compareFrom=2026-11-02&compareTo=2026-11-15&top=1"))!;
        Assert.Equal(["2026-11-16 to 2026-11-22", "2026-11-23 to 2026-11-29"], r["periods"]!.AsArray().Select(p => p!["label"].S()));
        JsonObject drill = r["drillDown"]!.AsObject();
        Assert.Equal("2026-11-23 to 2026-11-29", drill["period"]!["label"].S());
        Assert.Equal("day", drill["partsGranularity"].S());
        Assert.Equal(7, drill["parts"]!.AsArray().Count);
        Assert.Equal("2026-11-25", drill["worstDay"].S());
        Assert.False(drill["finerNeedsRows"]!.GetValue<bool>());
        Assert.Single(r["terminals"]!["worst"]!.AsArray());
        // Nothing in the comparison range: no changes, and a note says so. As on the Overview, rule failures without
        // failures before still count as new; events and terminals need comparison data.
        Assert.Null(r["summary"]!["changePct"]);
        Assert.Equal(["rule_failures:pay", $"missing_days:{Wf}"], r["issues"]!.AsArray().Select(i => $"{i!["kind"].S()}:{i["subject"].S()}"));
        Assert.Contains(r["notes"]!.AsArray(), n => n.S().StartsWith("The comparison range has no data", StringComparison.Ordinal));

        foreach (string bad in new[]
        {
            "from=2026-11-01&to=2026-11-02",
            $"workflow={Wf}&from=2026-11-02&to=2026-11-01",
            $"workflow={Wf}&from=2025-01-01&to=2026-11-01",
            $"workflow={Wf}&from=2026-11-01&to=2026-11-02&granularity=hour",
            $"workflow={Wf}&from=2026-11-01&to=2026-11-02&compareFrom=2026-10-01",
            $"workflow={Wf}&from=2026-11-01&to=2026-11-02&top=0",
            "workflow=nope&from=2026-11-01&to=2026-11-02",
        })
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await viewer.GetAsync($"/api/v1/reports?{bad}")).StatusCode);
        }
    }

    [Fact]
    public async Task A_set_of_workflows_adds_up_per_terminal_and_keeps_rules_apart()
    {
        const string A = "wf-rep-s1", B = "wf-rep-s2";
        await Seed(A, $"{A}-a");
        using (HttpClient b = await api.IngestClient($"{B}-a", B))
        {
            await Helpers.CreateWorkflow(api, B);
            string before = NewRun(), now = NewRun();
            Assert.Equal(HttpStatusCode.NoContent, (await b.PostAsJsonAsync("/ingest/summaries", Rows.Batch(0, Summary(B, before, "T1", "2026-11-16", 50)))).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await b.PostAsJsonAsync("/ingest/summaries", Rows.Batch(1, Summary(B, now, "T1", "2026-11-23", 100)))).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await b.PostAsJsonAsync("/ingest/categories", Rows.Batch(2, Category(B, now, "door", "2026-11-23", 40)))).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await b.PostAsJsonAsync("/ingest/rules", Rows.Batch(3,
                RuleSummary(B, now, "completed", "T1", "2026-11-25", 5), RuleSummary(B, now, "failed", "T1", "2026-11-25", 5)))).StatusCode);
        }

        using HttpClient viewer = api.PortalClient("viewer");
        JsonObject r = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/reports?workflow={A},{B}&from=2026-11-23&to=2026-11-29"))!;

        Assert.Equal([A, B], r["summary"]!["workflows"]!.AsArray().Select(w => w!["workflow"].S()));
        Assert.Equal(1026, r["summary"]!["current"]!["matched"]!.GetValue<long>());
        Assert.Equal(100, r["summary"]!["workflows"]![1]!["current"]!["matched"]!.GetValue<long>());

        JsonArray charts = r["charts"]!.AsArray();
        Assert.Equal([A, B, "all workflows"], charts.Single(c => c!["id"].S() == "matches-over-time")!["series"]!.AsArray().Select(x => x!["name"].S()));
        string[] categorySeries = [.. charts.Single(c => c!["id"].S() == "categories-over-time")!["series"]!.AsArray().Select(x => x!["name"].S())];
        Assert.Contains("symptom: jam", categorySeries);
        Assert.Contains("symptom: door", categorySeries);
        Assert.Contains(charts, c => c!["id"].S() == $"rule-outcomes:{A}:pay");
        Assert.Contains(charts, c => c!["id"].S() == $"rule-outcomes:{B}:pay");

        // T1 adds up both workflows: 920 + 100 matches, 30 + 5 failures.
        JsonObject t1 = r["terminals"]!["worst"]!.AsArray().Single(t => t!["terminal"].S() == "T1")!.AsObject();
        Assert.Equal(1020, t1["matched"]!.GetValue<long>());
        Assert.Equal(35, t1["ruleFailures"]!.GetValue<long>());
        Assert.Equal(50, t1["ruleInstances"]!.GetValue<long>());
    }

    [Fact]
    public async Task A_year_stays_small_enough_for_a_model()
    {
        const string Wf = "wf-rep-y";
        await Seed(Wf, $"{Wf}-a");
        using HttpClient viewer = api.PortalClient("viewer");
        string body = await viewer.GetStringAsync($"/api/v1/reports?workflow={Wf}&from=2025-12-01&to=2026-11-30");
        JsonObject r = JsonNode.Parse(body)!.AsObject();
        Assert.Equal("month", r["range"]!["granularity"].S());
        // Charts over time have one point per month, not per day.
        Assert.Equal(12, r["charts"]!.AsArray().Single(c => c!["id"].S() == "matches-over-time")!["x"]!.AsArray().Count);
        // The worst month is drilled into weeks, not 30 days.
        Assert.Equal("week", r["drillDown"]!["partsGranularity"].S());
        Assert.True(body.Length < 15_000, $"a year's report is {body.Length} characters");
    }
}
