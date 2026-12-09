// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Fbmcp.Api.Core;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Fbmcp.Api.IntegrationTests;

/// <summary>Dataset measures from fbmcp-w (docs/features/measures.md).</summary>
public class MeasureTests(ApiFactory api) : IClassFixture<ApiFactory>
{
    private static string NewRun() => Ids.NewUlid(DateTimeOffset.UtcNow);

    private async Task Store(string id, string mode = "append")
    {
        JsonObject config = Helpers.Workflow(id);
        config["schemaVersion"] = 4;
        config["report"]!["attributes"] = new JsonArray("grade", "subject", "name");
        config["dataset"] = new JsonObject
        {
            ["shape"] = "measurements",
            ["mode"] = mode,
            ["fields"] = new JsonObject { ["grade"] = "measure", ["subject"] = "dimension", ["name"] = "personal" },
        };
        using HttpClient portal = api.PortalClient("operator");
        using var req = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/workflows/{id}/config") { Content = JsonContent.Create(new { config }) };
        req.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
        Assert.Equal(HttpStatusCode.OK, (await portal.SendAsync(req)).StatusCode);
    }

    private static JsonObject Row(string agent, string workflow, string runId, string day, string dimension, string value, string measure,
        long n, double sum = 0, double? min = null, double? max = null, JsonObject? sketch = null, long invalid = 0)
    {
        var r = new JsonObject
        {
            ["run_id"] = runId, ["instance"] = agent, ["workflow"] = workflow, ["config_hash"] = "", ["cycle_id"] = "",
            ["day"] = day, ["dimension"] = dimension, ["value"] = value, ["measure"] = measure, ["n"] = n,
        };
        if (measure.Length == 0) return r;
        r["invalid"] = invalid;
        r["sum"] = sum;
        r["min"] = min;
        r["max"] = max;
        r["sketch"] = sketch;
        return r;
    }

    private static JsonObject Sketch(params double[] values)
    {
        double[] v = [.. values.Distinct().Order()];
        return new JsonObject
        {
            ["v"] = new JsonArray([.. v.Select(x => (JsonNode?)x)]),
            ["n"] = new JsonArray([.. v.Select(x => (JsonNode?)values.Count(y => y == x))]),
        };
    }

    private static async Task<HttpStatusCode> Send(HttpClient a, long request, params JsonObject[] rows) =>
        (await a.PostAsJsonAsync("/ingest/measures", Rows.Batch(request, [.. rows.Select(r => r.DeepClone().AsObject())]))).StatusCode;

    private async Task<JsonObject> List(string query)
    {
        using HttpClient viewer = api.PortalClient("viewer");
        return (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/measures?{query}"))!;
    }

    [Fact]
    public async Task Groups_sent_twice_add_up_and_a_retried_request_counts_once()
    {
        const string wf = "wf-measures-merge";
        await Store(wf);
        using HttpClient a = await api.IngestClient("meas-a", wf);
        string run = NewRun();
        JsonObject[] first =
        [
            Row("meas-a", wf, run, "2026-12-01", "subject", "Math", "grade", 2, 14, 6, 8, Sketch(6, 8)),
            Row("meas-a", wf, run, "2026-12-01", "subject", "Art", "grade", 1, 9, 9, 9, Sketch(9), invalid: 1),
            Row("meas-a", wf, run, "2026-12-01", "subject", "Math", "", 2),
            Row("meas-a", wf, run, "2026-12-01", "subject", "Art", "", 2),
        ];
        Assert.Equal(HttpStatusCode.NoContent, await Send(a, 1, first));
        Assert.Equal(HttpStatusCode.NoContent, await Send(a, 1, first));
        Assert.Equal(HttpStatusCode.NoContent, await Send(a, 2,
            Row("meas-a", wf, run, "2026-12-01", "subject", "Math", "grade", 1, 10, 10, 10, Sketch(10)),
            Row("meas-a", wf, run, "2026-12-02", "subject", "Math", "grade", 1, 4, 4, 4, Sketch(4))));

        JsonObject page = await List($"workflow={wf}&dimension=subject&measure=grade&sort=mean");
        Assert.Equal(2, page["total"]!.GetValue<int>());
        JsonArray items = page["items"]!.AsArray();
        Assert.Equal("Art", (string?)items[0]!["value"]);
        Assert.Equal(1, items[0]!["invalid"]!.GetValue<long>());
        JsonNode math = items[1]!;
        Assert.Equal((4L, 28.0, 7.0, 4.0, 10.0), (math["n"]!.GetValue<long>(), math["sum"]!.GetValue<double>(),
            math["mean"]!.GetValue<double>(), math["min"]!.GetValue<double>(), math["max"]!.GetValue<double>()));
        Assert.Equal(6, math["p50"]!.GetValue<double>());
        Assert.Equal(10, math["p90"]!.GetValue<double>());

        // A day range leaves out the other days; the row count is measure "".
        JsonObject day = await List($"workflow={wf}&dimension=subject&measure=grade&from=2026-12-02&to=2026-12-03");
        Assert.Equal(4, Assert.Single(day["items"]!.AsArray())!["sum"]!.GetValue<double>());
        JsonObject counts = await List($"workflow={wf}&dimension=subject&search=ma");
        Assert.Equal(2, Assert.Single(counts["items"]!.AsArray())!["n"]!.GetValue<long>());
        Assert.Null(counts["items"]![0]!["mean"]);

        using HttpClient viewer = api.PortalClient("viewer");
        JsonObject d = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/measures/distribution?workflow={wf}&dimension=subject&measure=grade&value=Math"))!;
        Assert.True(d["exact"]!.GetValue<bool>());
        Assert.Equal([4.0, 6.0, 8.0, 10.0], d["points"]!.AsArray().Select(p => p!["value"]!.GetValue<double>()));
        Assert.Equal(HttpStatusCode.NotFound,
            (await viewer.GetAsync($"/api/v1/measures/distribution?workflow={wf}&dimension=subject&measure=grade&value=Music")).StatusCode);
    }

    [Fact]
    public async Task A_config_with_a_bad_view_is_refused_and_good_views_are_stored()
    {
        JsonObject config = Helpers.Workflow("wf-views");
        config["schemaVersion"] = 4;
        config["report"]!["attributes"] = new JsonArray("grade", "subject");
        config["dataset"] = new JsonObject
        {
            ["shape"] = "measurements",
            ["fields"] = new JsonObject { ["grade"] = "measure", ["subject"] = "dimension" },
            ["views"] = new JsonArray(new JsonObject { ["kind"] = "measures", ["title"] = "By subject", ["measure"] = "subject" }),
        };
        using HttpClient portal = api.PortalClient("operator");
        async Task<HttpResponseMessage> Put()
        {
            using var req = new HttpRequestMessage(HttpMethod.Put, "/api/v1/workflows/wf-views/config") { Content = JsonContent.Create(new { config }) };
            req.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
            return await portal.SendAsync(req);
        }
        using HttpResponseMessage bad = await Put();
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Contains("dataset.views[0].measure", await bad.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        config["dataset"]!["views"]![0]!["measure"] = "grade";
        config["dataset"]!["views"]![0]!["dimension"] = "subject";
        using HttpResponseMessage good = await Put();
        Assert.Equal(HttpStatusCode.OK, good.StatusCode);
    }

    [Fact]
    public async Task Personal_fields_and_bad_queries_are_refused()
    {
        const string wf = "wf-measures-personal";
        await Store(wf);
        using HttpClient viewer = api.PortalClient("viewer");
        Assert.Equal(HttpStatusCode.BadRequest, (await viewer.GetAsync($"/api/v1/measures?workflow={wf}&dimension=name")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await viewer.GetAsync($"/api/v1/measures?workflow={wf}&sort=median")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await viewer.GetAsync("/api/v1/measures?workflow=a,b")).StatusCode);

        using HttpClient a = await api.IngestClient("meas-p", wf);
        // The sketch must hold n values.
        Assert.Equal(HttpStatusCode.BadRequest, await Send(a, 1,
            Row("meas-p", wf, NewRun(), "", "subject", "Math", "grade", 3, 14, 6, 8, Sketch(6, 8))));
    }

    [Fact]
    public async Task A_snapshot_commit_deletes_the_older_runs_measures()
    {
        const string wf = "wf-measures-snap";
        await Store(wf, "snapshot");
        using HttpClient a = await api.IngestClient("meas-s", wf);
        string first = NewRun();
        await Task.Delay(5); // ULIDs of one millisecond are not ordered.
        string second = NewRun();
        Assert.Equal(HttpStatusCode.NoContent, await Send(a, 1, Row("meas-s", wf, first, "", "", "", "", 5)));
        Assert.Equal(HttpStatusCode.NoContent, await Send(a, 1, Row("meas-s", wf, second, "", "", "", "", 3)));
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/snapshots", new JsonObject
        {
            ["run_id"] = second, ["instance"] = "meas-s", ["workflow"] = wf, ["outcome"] = "commit", ["rows"] = 0,
        })).StatusCode);

        JsonObject all = await List($"workflow={wf}");
        Assert.Equal(3, Assert.Single(all["items"]!.AsArray())!["n"]!.GetValue<long>());
        Assert.Equal(0, await api.WithDb(db => db.RunMeasures.CountAsync(m => m.RunId == first)));

        // A measures request of the superseded run that was still in flight: the cleanup removes it.
        Assert.Equal(HttpStatusCode.NoContent, await Send(a, 2, Row("meas-s", wf, first, "", "", "", "", 7)));
        await api.WithScope(sp => sp.GetRequiredService<Fbmcp.Api.Core.Runs.Snapshots>().CleanStaleAsync(DateTimeOffset.UtcNow.AddHours(-1), default));
        Assert.Equal(0, await api.WithDb(db => db.RunMeasures.CountAsync(m => m.RunId == first)));
    }
}
