// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Fbmcp.Api.Core;
using Fbmcp.Api.Core.AutoReports;
using Fbmcp.Api.Core.Segments;
using Fbmcp.Api.Core.ReportDocuments;
using Fbmcp.Api.Data;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Fbmcp.Api.IntegrationTests;

/// <summary>The API with a stand-in for fbmcp-assist, so the tests choose what the model writes.</summary>
public sealed class AssistedApiFactory : ApiFactory
{
    internal FakeAssist Assist { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Assist:BaseUrl", "http://assist.test");
        builder.ConfigureServices(s => s.AddHttpClient<ReportSummaryClient>().ConfigurePrimaryHttpMessageHandler(() => new Handler(Assist)));
    }

    internal sealed class FakeAssist
    {
        public Func<JsonObject, HttpResponseMessage> Answer { get; set; } = _ => new HttpResponseMessage(HttpStatusCode.Conflict);
        public List<JsonObject> Asked { get; } = [];
    }

    private sealed class Handler(FakeAssist assist) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("http://assist.test/internal/v1/report-summary", request.RequestUri!.ToString());
            Assert.Null(request.Headers.Authorization);
            var body = (await request.Content!.ReadFromJsonAsync<JsonObject>(cancellationToken))!;
            assist.Asked.Add(body);
            return assist.Answer(body);
        }
    }
}

/// <summary>Automatic reports from schedule to stored document.</summary>
public class AutoReportTests(AssistedApiFactory api) : IClassFixture<AssistedApiFactory>
{
    private static int _last;

    /// <summary>A new prefix per test: they share one database, and every workspace in it gets reports.</summary>
    private static string Unique(string name) => name + Interlocked.Increment(ref _last).ToString(CultureInfo.InvariantCulture);

    private static JsonObject Dataset(string preset, string role, string title, string slots, string fields = "{}", string label = "Terminal") => new()
    {
        ["shape"] = "events",
        ["source"] = new JsonObject { ["label"] = label },
        ["fields"] = JsonNode.Parse(fields),
        ["dashboard"] = new JsonObject { ["preset"] = preset, ["role"] = role, ["title"] = title, ["slots"] = JsonNode.Parse(slots) },
    };

    private async Task Put(string workflow, JsonObject dataset, string? rules = null)
    {
        JsonObject config = Helpers.Workflow(workflow);
        config["dataset"] = dataset;
        if (rules is not null) config["rules"] = JsonNode.Parse(rules);
        using HttpClient admin = api.PortalClient("admin");
        using var req = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/workflows/{workflow}/config") { Content = JsonContent.Create(new { config }) };
        req.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
        using HttpResponseMessage r = await admin.SendAsync(req);
        Assert.True(r.StatusCode == HttpStatusCode.OK, await r.Content.ReadAsStringAsync());
    }

    private static JsonObject Summary(string wf, string runId, string terminal, string day, long matched)
    {
        JsonObject s = Rows.Summary($"{wf}-a", runId, terminal, matched);
        (s["workflow"], s["day"], s["first_ts"], s["last_ts"]) = (wf, day, $"{day}T08:00:00Z", $"{day}T09:00:00Z");
        return s;
    }

    private static JsonObject Rule(string wf, string runId, string outcome, string terminal, string day, long count, long ms)
    {
        long At(string t) => DateTimeOffset.Parse($"{day}T{t}Z", CultureInfo.InvariantCulture).ToUnixTimeMilliseconds() * 1_000_000;
        var sketch = new Fbmcp.Api.Core.Rules.RuleSketch();
        sketch.Add(Fbmcp.Api.Core.Rules.RuleSketch.Bucket(ms / count), count);
        return new()
        {
            ["instance"] = $"{wf}-a",
            ["cycle_id"] = "",
            ["backup_dir"] = "/backup",
            ["workflow"] = wf,
            ["workflow_revision"] = 1,
            ["config_hash"] = "cfg123",
            ["run_id"] = runId,
            ["rule"] = "out-of-service",
            ["outcome"] = outcome,
            ["terminal"] = terminal,
            ["day"] = day,
            ["count"] = count,
            ["dur_count"] = count,
            ["dur_sum_ms"] = ms,
            ["dur_min_ms"] = ms / count,
            ["dur_max_ms"] = ms / count,
            ["dur_sketch"] = sketch.ToJson(),
            ["first_ts"] = At("08:00:00"),
            ["last_ts"] = At("09:00:00"),
        };
    }

    private static JsonObject Measure(string wf, string runId, string day, string dimension, string value, string measure, long n, double sum) => new()
    {
        ["run_id"] = runId,
        ["instance"] = $"{wf}-a",
        ["workflow"] = wf,
        ["config_hash"] = "",
        ["cycle_id"] = "",
        ["day"] = day,
        ["dimension"] = dimension,
        ["value"] = value,
        ["measure"] = measure,
        ["n"] = n,
        ["invalid"] = 0,
        ["sum"] = sum,
        ["min"] = sum / n,
        ["max"] = sum / n,
        ["sketch"] = new JsonObject { ["v"] = new JsonArray(sum / n), ["n"] = new JsonArray(n) },
    };

    private static JsonObject Rows0(string wf, string runId, string day, string dimension, string value, long n)
    {
        JsonObject m = Measure(wf, runId, day, dimension, value, "", n, 0);
        foreach (string k in new[] { "invalid", "sum", "min", "max", "sketch" }) m.Remove(k);
        return m;
    }

    private async Task Send(string wf, string path, params JsonObject[] rows)
    {
        using HttpClient a = await api.IngestClient($"{wf}-a", wf);
        HttpResponseMessage r = await a.PostAsJsonAsync("/ingest/" + path, Rows.Batch(Interlocked.Increment(ref _last), rows));
        Assert.True(r.StatusCode == HttpStatusCode.NoContent, $"{path}: {r.StatusCode} {await r.Content.ReadAsStringAsync()}");
        // These runs have no end of their own.
        await api.WithDb(db => db.Runs.Where(x => x.WorkflowId == wf).ExecuteUpdateAsync(x => x.SetProperty(y => y.FinishedAt, DateTimeOffset.UtcNow)));
    }

    private const string OutOfService = """
        { "entries": [ { "kind": "duration", "name": "out-of-service", "display": { "question": "When were terminals out of service?", "caseOne": "outage", "caseMany": "outages",
          "outcomes": { "completed": { "label": "Out of service", "tone": "bad" } } } } ] }
        """;

    /// <summary>Two weeks of errors (2-8 and 9-15 November 2026) and one week of outages of a rules-only workflow.</summary>
    private async Task<string> Monitoring()
    {
        string id = Unique("mon"), errors = $"{id}-errors", flows = $"{id}-flows", title = $"Terminals {id}";
        await Put(errors, Dataset("monitoring", "errors", title, """{ "entity": "@source", "symptom": "fault" }""", """{ "fault": { "role": "dimension", "label": "Fault" } }"""));
        await Put(flows, Dataset("monitoring", "rules", title, "{}"), OutOfService);
        string run = Ids.NewUlid(DateTimeOffset.UtcNow), ruleRun = Ids.NewUlid(DateTimeOffset.UtcNow);
        await Send(errors, "summaries", Summary(errors, run, "T1", "2026-11-03", 100), Summary(errors, run, "T2", "2026-11-04", 50),
            Summary(errors, run, "T1", "2026-11-10", 900), Summary(errors, run, "T3", "2026-11-11", 100));
        await Send(errors, "measures", Rows0(errors, run, "2026-11-10", "", "", 900), Rows0(errors, run, "2026-11-10", "fault", "Card jam", 700), Rows0(errors, run, "2026-11-10", "fault", "No paper", 200));
        await Send(flows, "rules", Rule(flows, ruleRun, "completed", "T1", "2026-11-04", 2, 7_200_000), Rule(flows, ruleRun, "completed", "T1", "2026-11-10", 6, 43_200_000));
        return title;
    }

    /// <summary>A scope opened as the job opens it, with the factory's real licenses.</summary>
    private Task<T> Licensed<T>(Func<IServiceProvider, Task<T>> work) => api.WithScope(sp =>
    {
        Assert.True(LicensedScope.TryOpen(sp));
        return work(sp);
    });

    private Task<int?> TryRound() => api.Services.GetRequiredService<AutoReportRunner>().RunAsync(true, CancellationToken.None);

    /// <summary>A round, after the one the job may be doing: making a report by hand wakes it.</summary>
    private async Task<int> Round()
    {
        for (int i = 0; i < 100; i++)
        {
            if (await TryRound() is { } made) return made;
            await Task.Delay(50);
        }
        throw new TimeoutException("Another round never ended.");
    }

    [Fact]
    public async Task Terminal_names_are_known_after_a_restart()
    {
        string wf = Unique("names");
        await Put(wf, Dataset("monitoring", "errors", $"Names {wf}", """{ "entity": "@source" }""", "{}"));
        await using var conn = new Npgsql.NpgsqlConnection(api.ConnectionString);
        await conn.OpenAsync();
        await using var add = new Npgsql.NpgsqlCommand("INSERT INTO sources (terminal, archive, inner_archive, file) VALUES ($1, 'a', '', 'f') RETURNING source_key", conn)
        {
            Parameters = { new() { Value = wf } },
        };
        int key = (int)(await add.ExecuteScalarAsync())!;
        await using var second = new Npgsql.NpgsqlCommand("INSERT INTO sources (terminal, archive, inner_archive, file) VALUES ($1, 'b', '', 'f') RETURNING source_key", conn)
        {
            Parameters = { new() { Value = wf } },
        };
        // A new process starts with an empty catalog. What it stored itself since then must not hide that the rest is missing.
        using var started = new SegmentCatalog(Microsoft.Extensions.Options.Options.Create(new IngestOptions()));
        await started.KeysAsync(conn, [new SourceKey(wf + "-new", "a", "", "f")], default);
        Assert.Null(started.Source(key));
        await started.EnsureSourcesAsync(conn, default);
        Assert.Equal(wf, started.Source(key)?.Terminal);

        // Another instance stores a source, then this one stores a newer one.
        int other = (int)(await second.ExecuteScalarAsync())!;
        await started.KeysAsync(conn, [new SourceKey(wf + "-newer", "a", "", "f")], default);
        await started.EnsureSourcesAsync(conn, default);
        Assert.Equal(wf, started.Source(other)?.Terminal);
    }

    [Fact]
    public async Task A_round_that_is_cut_off_leaves_nothing_half_made_and_the_next_one_makes_the_report_once()
    {
        string title = await Monitoring();
        foreach (int ms in new[] { 1, 20, 60, 120 })
        {
            using var stop = new CancellationTokenSource(ms);
            try
            {
                await api.Services.GetRequiredService<AutoReportRunner>().RunAsync(true, stop.Token);
            }
            catch (OperationCanceledException)
            {
                // The server went down in the middle.
            }
            Assert.True((await Reports(title)).Length <= 1);
        }
        await Round();
        JsonObject made = Assert.Single(await Reports(title));
        Assert.Contains("Data coverage", Text(await Read(made)));
    }

    private async Task<JsonObject[]> Reports(string title)
    {
        using HttpClient viewer = api.PortalClient("viewer");
        JsonArray list = (await viewer.GetFromJsonAsync<JsonArray>("/api/v1/report-documents"))!;
        return [.. list.Select(r => r!.AsObject()).Where(r => r["automatic"]?["workspace"]?.GetValue<string>() == title)];
    }

    private async Task<JsonObject> Read(JsonObject summary)
    {
        using HttpClient viewer = api.PortalClient("viewer");
        return (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/report-documents/{summary["id"].S()}"))!;
    }

    private static string Text(JsonObject report) => string.Join('\n', report["blocks"]!.AsArray().Select(b => b!.ToJsonString(new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping })));

    [Fact]
    public async Task A_week_is_reported_once_with_rules_counts_and_coverage_and_no_ai_when_it_is_off()
    {
        string title = await Monitoring();
        Assert.True(await Round() >= 1);
        JsonObject made = Assert.Single(await Reports(title));
        Assert.Equal($"{title}: weekly report, 9–15 Nov 2026", made["title"].S());
        Assert.Equal(("weekly", "off", "AI mode was off."), (made["automatic"]!["cadence"].S(), made["automatic"]!["ai"].S(), made["automatic"]!["aiNote"].S()));
        Assert.Equal(("final", "everyone", false), (made["status"].S(), made["visibility"].S().ToLowerInvariant(), made["mine"]!.GetValue<bool>()));

        JsonObject report = await Read(made);
        string text = Text(report);
        Assert.DoesNotContain("no data** for these days", text); // The rules-only workflow has data: its outages.
        Assert.Contains("**6 outages, 12 hours in all.**", text);
        Assert.Contains("The week before: 2, 2 hours.", text);
        Assert.Contains("\"1,000\"", text); // Errors of the week.
        Assert.Contains("+567% on the week before (150)", text);
        Assert.Contains("Worst terminals", text);
        Assert.Contains("**T1** has the most: 900, 90% of all 2 terminals.", text);
        Assert.Contains("**Card jam** is the most common with 700, then No paper (200).", text);
        Assert.Contains("There is data on 2 of the 7 days.", text);
        Assert.Contains("The week before has data on 2 of its 7 days.", text);
        // The summary lists what it counts.
        string summary = report["blocks"]!.AsArray().First(b => b!["type"].S() == "text")!["text"].S()!;
        string needs = report["blocks"]!.AsArray().SkipWhile(b => b!["text"]?.S() != "Needs attention").Skip(1).First()!["text"].S()!;
        Assert.Contains(needs.Split('\n')[0], summary);
        Assert.Contains("1 sent nothing now, but did in the week before:** T2", text);
        JsonObject chart = report["blocks"]!.AsArray().First(b => b!["type"].S() == "chart")!.AsObject();
        Assert.Equal(chart["snapshot"]!["labels"]!.AsArray().Count, chart["snapshot"]!["series"]![0]!["values"]!.AsArray().Count);

        // The next round finds nothing to do, also when two instances try at once.
        await Task.WhenAll(TryRound(), TryRound());
        Assert.Single(await Reports(title));
    }

    [Fact]
    public async Task Two_rounds_at_once_and_a_lost_lock_still_make_one_report()
    {
        string title = await Monitoring();
        ReportWorkspace w = (await api.WithScope(sp => sp.GetRequiredService<AutoReportService>().WorkspacesAsync(default))).Single(x => x.Title == title);
        DateTimeOffset newest = new(2026, 11, 11, 9, 0, 0, TimeSpan.Zero);
        // Straight to the service, past the lock: the unique index and keys are what is left.
        (ReportDocument? Made, DateTimeOffset? Waiting)[] r = await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(_ => Licensed(sp => sp.GetRequiredService<AutoReportService>().RunDueAsync(w, "weekly", newest, null, default))));
        Assert.Single(r, x => x.Made is not null);
        Assert.Single(await Reports(title));
    }

    [Fact]
    public async Task A_running_import_holds_the_report_back_until_the_limit()
    {
        string title = await Monitoring();
        ReportWorkspace w = (await api.WithScope(sp => sp.GetRequiredService<AutoReportService>().WorkspacesAsync(default))).Single(x => x.Title == title);
        await api.WithDb(db => db.Runs.Where(x => x.WorkflowId == w.Ids[0]).ExecuteUpdateAsync(x => x.SetProperty(y => y.FinishedAt, (DateTimeOffset?)null)));
        DateTimeOffset newest = new(2026, 11, 11, 9, 0, 0, TimeSpan.Zero), now = DateTimeOffset.UtcNow;
        Task<(ReportDocument? Made, DateTimeOffset? Waiting)> Run(DateTimeOffset? since) =>
            Licensed(sp => sp.GetRequiredService<AutoReportService>().RunDueAsync(w, "weekly", newest, since, default));
        (ReportDocument? made, DateTimeOffset? waiting) = await Run(null);
        Assert.Null(made);
        Assert.NotNull(waiting);
        Assert.Equal(now.AddHours(-1), (await Run(now.AddHours(-1))).Waiting);
        Assert.NotNull((await Run(now.AddHours(-7))).Made);
    }

    [Fact]
    public async Task The_ai_text_is_added_under_the_calculated_summary_and_gets_no_more_than_the_report()
    {
        string title = await Monitoring();
        api.Assist.Answer = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { text = "**Outages tripled.** T1 needs a visit." }) };
        try
        {
            await Round();
        }
        finally
        {
            api.Assist.Answer = _ => new HttpResponseMessage(HttpStatusCode.Conflict);
        }
        JsonObject made = Assert.Single(await Reports(title));
        Assert.Equal("added", made["automatic"]!["ai"].S());
        JsonArray blocks = (await Read(made))["blocks"]!.AsArray();
        Assert.Equal("Summary", blocks[0]!["text"].S());
        Assert.Null(blocks[1]!["ai"]);
        Assert.True(blocks[2]!["ai"]!.GetValue<bool>());
        Assert.Equal("**Outages tripled.** T1 needs a visit.", blocks[2]!["text"].S());
        JsonObject asked = api.Assist.Asked.Single(a => a["title"].S().StartsWith(title + ":", StringComparison.Ordinal));
        Assert.Equal(["facts", "notes", "preset", "title"], asked.Select(k => k.Key).Order(StringComparer.Ordinal));
        Assert.Contains("6 outages", asked["facts"].S());
    }

    [Fact]
    public async Task An_ai_that_fails_is_tried_twice_and_the_report_stays_whole()
    {
        string title = await Monitoring();
        api.Assist.Answer = _ => new HttpResponseMessage(HttpStatusCode.UnprocessableEntity) { Content = JsonContent.Create(new { detail = "The AI text held a number that is not in the report." }) };
        try
        {
            await Round();
            Assert.Equal("pending", Assert.Single(await Reports(title))["automatic"]!["ai"].S());
            await Round();
            await Round();
        }
        finally
        {
            api.Assist.Answer = _ => new HttpResponseMessage(HttpStatusCode.Conflict);
        }
        JsonObject made = Assert.Single(await Reports(title));
        Assert.Equal(("failed", "The AI text held a number that is not in the report."), (made["automatic"]!["ai"].S(), made["automatic"]!["aiNote"].S()));
        Assert.Equal(2, api.Assist.Asked.Count(a => a["title"].S().StartsWith(title + ":", StringComparison.Ordinal)));
        Assert.DoesNotContain("\"ai\":true", Text(await Read(made)));
    }

    [Fact]
    public async Task Admins_change_schedules_and_operators_make_reports_and_delete_them()
    {
        string title = await Monitoring();
        using HttpClient admin = api.PortalClient("admin");
        using HttpClient op = api.PortalClient("operator");
        using HttpClient viewer = api.PortalClient("viewer");
        object Body(bool enabled, bool useAi, string cadence = "weekly") => new { preset = "monitoring", workspace = title, cadence, enabled, useAi };
        JsonObject[] mine = [.. (await viewer.GetFromJsonAsync<JsonArray>("/api/v1/report-schedules"))!.Select(s => s!.AsObject()).Where(s => s["workspace"].S() == title)];
        Assert.Equal(["daily:False:True", "weekly:True:True", "monthly:False:True"], mine.Select(s => $"{s["cadence"].S()}:{s["enabled"]!.GetValue<bool>()}:{s["useAi"]!.GetValue<bool>()}"));

        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PutAsJsonAsync("/api/v1/report-schedules", Body(false, false))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await op.PutAsJsonAsync("/api/v1/report-schedules", Body(false, false))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync("/api/v1/report-schedules", Body(false, false))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync("/api/v1/report-schedules", Body(true, true, "hourly"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PutAsJsonAsync("/api/v1/report-schedules", new { preset = "monitoring", workspace = "nowhere", cadence = "weekly", enabled = true, useAi = true })).StatusCode);
        await Round();
        Assert.Empty(await Reports(title));

        // By hand: any period that is over, switched off or not, and without AI as the schedule says.
        object Make(string? day) => new { preset = "monitoring", workspace = title, cadence = "weekly", day };
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync("/api/v1/report-schedules/produce", Make(null))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await op.PostAsJsonAsync("/api/v1/report-schedules/produce", Make("2026-11-05"))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await op.PostAsJsonAsync("/api/v1/report-schedules/produce", Make("2020-01-01"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await op.PostAsJsonAsync("/api/v1/report-schedules/produce", Make("2090-01-01"))).StatusCode);
        JsonObject first = Assert.Single(await Reports(title));
        Assert.Equal("never", first["automatic"]!["ai"].S());
        Assert.Equal(HttpStatusCode.OK, (await op.PostAsJsonAsync("/api/v1/report-schedules/produce", Make("2026-11-02"))).StatusCode);
        Assert.Equal(first["id"].S(), Assert.Single(await Reports(title))["id"].S());

        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync("/api/v1/report-schedules", Body(true, false))).StatusCode);
        await Round();
        JsonObject newest = (await Reports(title)).Single(r => r["id"].S() != first["id"].S());
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.DeleteAsync($"/api/v1/report-documents/{newest["id"].S()}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await op.DeleteAsync($"/api/v1/report-documents/{newest["id"].S()}")).StatusCode);
        await Round();
        Assert.Single(await Reports(title)); // A deleted report does not come back by itself.
    }

    [Fact]
    public async Task Data_that_comes_late_marks_the_report_until_it_is_made_again()
    {
        string title = await Monitoring();
        await Round();
        JsonObject made = Assert.Single(await Reports(title));
        Assert.False(made["automatic"]!["newerData"]!.GetValue<bool>());
        string wf = (await api.WithDb(db => db.ReportDocuments.Where(r => r.Workspace == title).Select(r => r.Workflows!).SingleAsync()))[0];
        await Send(wf, "summaries", Summary(wf, Ids.NewUlid(DateTimeOffset.UtcNow), "T9", "2026-11-12", 5));
        await Round();
        Assert.True(Assert.Single(await Reports(title))["automatic"]!["newerData"]!.GetValue<bool>());
        using HttpClient op = api.PortalClient("operator");
        await op.PostAsJsonAsync("/api/v1/report-schedules/produce", new { preset = "monitoring", workspace = title, cadence = "weekly" });
        JsonObject again = Assert.Single(await Reports(title));
        Assert.False(again["automatic"]!["newerData"]!.GetValue<bool>());
        Assert.Contains("T9", Text(await Read(again)));
    }

    [Fact]
    public async Task A_rules_only_workflow_is_judged_by_its_rules_not_by_missing_rows()
    {
        string title = await Monitoring();
        string flows = (await api.WithScope(sp => sp.GetRequiredService<AutoReportService>().WorkspacesAsync(default))).Single(x => x.Title == title).Ids[1];
        using HttpClient viewer = api.PortalClient("viewer");
        async Task<string[]> Kinds(string from, string to) =>
            [.. (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/reports?workflow={flows}&from={from}&to={to}"))!["issues"]!.AsArray().Select(i => i!["kind"].S())];
        string[] now = await Kinds("2026-11-09", "2026-11-15");
        Assert.DoesNotContain("no_data", now);
        Assert.Contains(now, k => k.StartsWith("rule_", StringComparison.Ordinal));
        Assert.Equal(["no_data"], await Kinds("2026-11-16", "2026-11-22")); // Results the week before, none now.
        Assert.Empty(await Kinds("2026-12-07", "2026-12-13")); // None in either: nothing changed.
    }

    // Other verticals: only a recipe, no code.

    private async Task<string> Build(string recipe, string title, string day)
    {
        ReportRecipe r = ReportRecipe.Parse(recipe);
        ReportSpanDays days = ReportCalendar.PeriodOf(DateOnly.Parse(day, CultureInfo.InvariantCulture), "weekly");
        return await Licensed(async sp =>
        {
            ReportWorkspace w = ReportWorkspace.Of(await sp.GetRequiredService<Fbmcp.Api.Core.Configs.Datasets>().OfAsync(null, default)).Single(x => x.Title == title);
            IReadOnlyList<ReportBlock>? blocks = await sp.GetRequiredService<ReportBuilder>().BuildAsync(
                new BuildRequest(w, r, days, ReportCalendar.ComparedWith(days, "weekly"), "the week before", DateTimeOffset.UtcNow), default);
            var errors = new Dictionary<string, string[]>();
            ReportDocumentService.Check(new ReportInput("x", w.Preset, null, days.Start, days.End, blocks, "final", null), errors);
            Assert.Empty(errors);
            return ReportWords.Facts(blocks!, 100_000);
        });
    }

    [Fact]
    public async Task A_hotel_recipe_reports_rates_and_ranks_properties()
    {
        string id = Unique("hotel"), title = $"Hotels {id}";
        await Put(id, Dataset("hotels", "operations", title, """{ "entity": "property_id", "rates": ["occupancy", "adr", "guest"] }""", """
            { "property_id": { "role": "dimension", "label": "Property" }, "guest": "personal",
              "occupancy": { "role": "measure", "label": "Occupancy", "format": "percent", "unit": "ratio", "defaultAgg": "avg" },
              "adr": { "role": "measure", "label": "ADR", "format": "currency", "unit": "EUR", "defaultAgg": "avg" } }
            """, "File"));
        string run = Ids.NewUlid(DateTimeOffset.UtcNow);
        JsonObject[] Day(string day, double city, double resort) =>
        [
            Rows0(id, run, day, "", "", 2),
            Measure(id, run, day, "", "", "occupancy", 2, city + resort), Measure(id, run, day, "", "", "adr", 2, 300),
            Measure(id, run, day, "property_id", "CITY", "occupancy", 1, city), Measure(id, run, day, "property_id", "RESORT", "occupancy", 1, resort),
        ];
        await Send(id, "measures", [.. Day("2026-11-03", 0.5, 0.5), .. Day("2026-11-10", 0.9, 0.6)]);
        string text = await Build("""
            { "preset": "hotels", "sections": [
              { "kind": "summary", "heading": "Summary" },
              { "kind": "figures", "heading": "Key figures", "figures": [ { "role": "operations", "slot": "rates" } ] },
              { "kind": "ranking", "heading": "Properties", "slot": "entity", "measure": "rates" },
              { "kind": "coverage", "heading": "Data coverage" } ] }
            """, title, "2026-11-10");
        Assert.Contains("- Occupancy: 75% (+50% on the week before (50%))", text);
        Assert.Contains("- ADR: 150 EUR (unchanged on the week before (150 EUR))", text);
        Assert.Contains("**CITY** is highest with 90%, **RESORT** lowest with 60%.", text);
        Assert.Contains("Property | Occupancy | The week before | Change", text);
        Assert.Contains("CITY | 90% | 50% | +80%", text);
        Assert.DoesNotContain("erminal", text);
        Assert.DoesNotContain("uest", text);
    }

    [Fact]
    public async Task A_real_estate_recipe_reports_sales_prices_and_places()
    {
        string id = Unique("sales"), title = $"Homes {id}";
        await Put(id, Dataset("real-estate", "sales", title, """{ "price": "price", "geography": ["county", "district"], "propertyType": "type" }""", """
            { "county": { "role": "dimension", "label": "County" }, "district": "dimension", "type": { "role": "dimension", "label": "Property type" },
              "price": { "role": "measure", "label": "Sale price", "format": "currency", "unit": "GBP", "defaultAgg": "p50" } }
            """, "File"));
        string run = Ids.NewUlid(DateTimeOffset.UtcNow);
        await Send(id, "summaries", Summary(id, run, "ppd.csv", "2026-11-10", 5));
        await Send(id, "measures", Rows0(id, run, "2026-11-10", "", "", 5), Measure(id, run, "2026-11-10", "", "", "price", 5, 1_500_000),
            Rows0(id, run, "2026-11-10", "county", "KENT", 4), Rows0(id, run, "2026-11-10", "county", "DEVON", 1),
            Rows0(id, run, "2026-11-10", "type", "Flat", 3), Rows0(id, run, "2026-11-10", "type", "Detached", 2));
        string text = await Build("""
            { "preset": "real-estate", "sections": [
              { "kind": "figures", "heading": "Key figures", "figures": [ { "role": "sales", "label": "Sales" }, { "role": "sales", "slot": "price" } ] },
              { "kind": "ranking", "heading": "Where homes sold", "slot": "geography" },
              { "kind": "breakdown", "heading": "What sold", "slot": "propertyType" } ] }
            """, title, "2026-11-10");
        Assert.Contains("- Sales: 5", text);
        Assert.Contains("- Sale price: 300,000 GBP", text);
        Assert.Contains("**KENT** has the most: 4, 80% of all 2 counties.", text);
        Assert.Contains("**Flat** is the most common with 3, then Detached (2).", text);
    }
}

/// <summary>Without usable licenses nothing is made.</summary>
public class UnlicensedAutoReportTests(UnlicensedApiFactory api) : IClassFixture<UnlicensedApiFactory>
{
    [Fact]
    public async Task No_report_is_made_without_a_license()
    {
        await using (AsyncServiceScope scope = api.Services.CreateAsyncScope())
        {
            Assert.False(LicensedScope.TryOpen(scope.ServiceProvider));
        }
        Assert.Equal(0, await api.Services.GetRequiredService<AutoReportRunner>().RunAsync(true, CancellationToken.None));
    }
}
