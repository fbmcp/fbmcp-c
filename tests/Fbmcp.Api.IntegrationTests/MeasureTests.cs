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

    [Fact]
    public async Task A_new_export_is_compared_with_the_one_it_replaced()
    {
        const string wf = "wf-measures-changes";
        await Store(wf, "snapshot");
        using HttpClient a = await api.IngestClient("meas-c", wf);
        async Task Export(string run, long request, double math, double portuguese, long rows)
        {
            Assert.Equal(HttpStatusCode.NoContent, await Send(a, request,
                Row("meas-c", wf, run, "", "", "", "", rows),
                Row("meas-c", wf, run, "", "subject", "Math", "grade", 20, 20 * math, math, math, Sketch([.. Enumerable.Repeat(math, 20)])),
                Row("meas-c", wf, run, "", "subject", "Portuguese", "grade", 20, 20 * portuguese, portuguese, portuguese, Sketch([.. Enumerable.Repeat(portuguese, 20)])),
                Row("meas-c", wf, run, "", "subject", "Math", "", rows / 2),
                Row("meas-c", wf, run, "", "name", "Ann", "", rows / 2)));
            Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/snapshots", new JsonObject
            {
                ["run_id"] = run, ["instance"] = "meas-c", ["workflow"] = wf, ["outcome"] = "commit", ["rows"] = 0,
            })).StatusCode);
        }
        using HttpClient viewer = api.PortalClient("viewer");
        string first = NewRun();
        await Export(first, 1, 10, 12, 40);
        JsonObject one = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/measures/changes?workflow={wf}"))!;
        Assert.Null(one["previous"]);
        Assert.Empty(one["items"]!.AsArray());

        await Task.Delay(5); // ULIDs of one millisecond are not ordered.
        await Export(NewRun(), 2, 8, 12, 80);
        JsonObject two = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/measures/changes?workflow={wf}"))!;

        Assert.Equal(first, two["previous"]!["runId"]!.GetValue<string>());
        JsonArray items = two["items"]!.AsArray();
        // Math's rows doubled (20 to 40): +100%; its average fell from 10 to 8: -20%. Portuguese did not change.
        Assert.Equal(["subject/Math/", "subject/Math/grade"], items.Select(i => $"{i!["dimension"]}/{i["value"]}/{i["measure"]}"));
        Assert.Equal(10, items[1]!["beforeMean"]!.GetValue<double>(), 6);
        Assert.Equal(8, items[1]!["afterMean"]!.GetValue<double>(), 6);
        // The personal field "name" is never compared.
        Assert.DoesNotContain(items, i => i!["dimension"]!.GetValue<string>() == "name");
        Assert.Equal(HttpStatusCode.BadRequest, (await viewer.GetAsync($"/api/v1/measures/changes?workflow={wf}&limit=0")).StatusCode);
    }

    private async Task StoreSubject(string id, string subjectField = "student_id", string shape = "measurements")
    {
        JsonObject config = Helpers.Workflow(id);
        config["schemaVersion"] = 4;
        config["report"]!["attributes"] = new JsonArray(subjectField, "grade", "sex", "name");
        config["dataset"] = new JsonObject
        {
            ["shape"] = shape,
            ["fields"] = new JsonObject { [subjectField] = "id", ["grade"] = "measure", ["sex"] = "dimension", ["name"] = "personal" },
            ["subject"] = new JsonObject { ["field"] = subjectField, ["label"] = "Student" },
        };
        using HttpClient portal = api.PortalClient("operator");
        using var req = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/workflows/{id}/config") { Content = JsonContent.Create(new { config }) };
        req.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
        Assert.Equal(HttpStatusCode.OK, (await portal.SendAsync(req)).StatusCode);
    }

    private async Task<HttpResponseMessage> Join(JsonObject body)
    {
        using HttpClient viewer = api.PortalClient("viewer");
        return await viewer.PostAsJsonAsync("/api/v1/measures/join", body);
    }

    private static JsonObject Col(string name, string wf, string kind, string? field = null) =>
        new() { ["name"] = name, ["workflow"] = wf, ["kind"] = kind, ["field"] = field };

    [Fact]
    public async Task A_join_where_keeps_only_the_subjects_that_pass_and_refuses_a_bad_condition()
    {
        const string grades = "wf-where-grades";
        await StoreSubject(grades);
        using HttpClient g = await api.IngestClient("where-g", grades);
        string run = NewRun();
        Assert.Equal(HttpStatusCode.NoContent, await Send(g, 1,
            Row("where-g", grades, run, "2026-12-01", "student_id", "S1", "grade", 1, 18, 18, 18, Sketch(18)),
            Row("where-g", grades, run, "2026-12-01", "student_id", "S2", "grade", 1, 8, 8, 8, Sketch(8)),
            Row("where-g", grades, run, "2026-12-01", "student_id", "S3", "grade", 1, 12, 12, 12, Sketch(12))));

        var body = new JsonObject
        {
            ["columns"] = new JsonArray(Col("mean", grades, "mean", "grade")),
            ["where"] = new JsonArray(new JsonObject { ["column"] = "mean", ["min"] = 10 }),
        };
        using HttpResponseMessage ok = await Join(body);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        JsonObject r = (await ok.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal(2, r["total"]!.GetValue<int>());
        Assert.Equal(["S1", "S3"], r["items"]!.AsArray().Select(i => i!["subject"]!.GetValue<string>()).Order());

        body["where"] = new JsonArray(new JsonObject { ["column"] = "nope", ["values"] = new JsonArray("x") });
        Assert.Equal(HttpStatusCode.BadRequest, (await Join(body)).StatusCode);
        body["where"] = new JsonArray(new JsonObject { ["column"] = "mean" });
        Assert.Equal(HttpStatusCode.BadRequest, (await Join(body)).StatusCode);
    }

    [Fact]
    public async Task Workflows_are_joined_by_subject_with_missing_subjects_counted()
    {
        const string grades = "wf-join-grades", incidents = "wf-join-incidents", students = "wf-join-students";
        await StoreSubject(grades);
        await StoreSubject(incidents);
        await StoreSubject(students, shape: "records");

        using HttpClient g = await api.IngestClient("join-g", grades);
        string gRun = NewRun();
        Assert.Equal(HttpStatusCode.NoContent, await Send(g, 1,
            Row("join-g", grades, gRun, "2026-12-01", "student_id", "S1", "grade", 2, 28, 12, 16, Sketch(12, 16)),
            Row("join-g", grades, gRun, "2026-12-02", "student_id", "S1", "grade", 1, 8, 8, 8, Sketch(8)),
            Row("join-g", grades, gRun, "2026-12-01", "student_id", "S2", "grade", 1, 18, 18, 18, Sketch(18)),
            Row("join-g", grades, gRun, "2026-12-01", "student_id", "S3", "grade", 1, 5, 5, 5, Sketch(5))));
        using HttpClient i = await api.IngestClient("join-i", incidents);
        string iRun = NewRun();
        Assert.Equal(HttpStatusCode.NoContent, await Send(i, 1,
            Row("join-i", incidents, iRun, "2026-12-01", "student_id", "S3", "", 3),
            Row("join-i", incidents, iRun, "2026-12-01", "student_id", "S4", "", 1)));

        using HttpClient s = await api.IngestClient("join-s", students);
        string sRun = NewRun();
        JsonObject Student(string id, string sex, long line)
        {
            JsonObject row = Rows.Detail("join-s", sRun, $"{id},{sex}", ts: null, line: line, attrs: new JsonObject
            { ["student_id"] = id, ["sex"] = sex, ["name"] = "Secret " + id });
            row["workflow"] = students;
            return row;
        }
        Assert.Equal(HttpStatusCode.NoContent, (await s.PostAsJsonAsync("/ingest/rows", Rows.Batch(0,
            Student("S1", "F", 1), Student("S2", "M", 2), Student("S3", "F", 3)))).StatusCode);

        var body = new JsonObject
        {
            ["columns"] = new JsonArray(Col("mean", grades, "mean", "grade"), Col("max", grades, "max", "grade"),
                Col("incidents", incidents, "count"), Col("sex", students, "dimension", "sex")),
            ["sort"] = "mean", ["desc"] = true,
        };
        using HttpResponseMessage ok = await Join(body);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        JsonObject r = (await ok.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal("student_id", r["subjectField"]!.GetValue<string>());
        Assert.Equal(4, r["total"]!.GetValue<int>());
        // Only S3 is in grades, incidents and students.
        Assert.Equal(1, r["matched"]!.GetValue<long>());
        JsonArray items = r["items"]!.AsArray();
        // Sorted by mean, highest first; S4 has no grade, so it is last.
        Assert.Equal(["S2", "S1", "S3", "S4"], items.Select(x => x!["subject"]!.GetValue<string>()));
        JsonNode s1 = items[1]!["values"]!;
        Assert.Equal(12.0, s1["mean"]!.GetValue<double>(), 6); // (28 + 8) / 3
        Assert.Equal(16.0, s1["max"]!.GetValue<double>());
        Assert.Null(s1["incidents"]);
        Assert.Equal("F", s1["sex"]!.GetValue<string>());
        JsonNode s3 = items[2]!["values"]!;
        Assert.Equal(3, s3["incidents"]!.GetValue<double>());
        Assert.Equal("F", s3["sex"]!.GetValue<string>());
        Assert.Null(items[3]!["values"]!["mean"]);
        Assert.Null(items[3]!["values"]!["sex"]);
        Assert.DoesNotContain("Secret", r.ToJsonString(), StringComparison.Ordinal);

        // Grouped by sex: the stats of each numeric column per value, and over every subject; a subject filter keeps them.
        body["groupBy"] = "sex";
        body["subject"] = "s3";
        using HttpResponseMessage grouped = await Join(body);
        Assert.Equal(HttpStatusCode.OK, grouped.StatusCode);
        JsonObject gr = (await grouped.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal(["S3"], gr["items"]!.AsArray().Select(x => x!["subject"]!.GetValue<string>()));
        Assert.Equal(1, gr["total"]!.GetValue<int>());
        JsonArray groups = gr["groups"]!.AsArray();
        Assert.Equal(["F", "M", null], groups.Select(x => x!["value"]?.GetValue<string>()));
        JsonNode f = groups[0]!;
        Assert.Equal(2, f["subjects"]!.GetValue<long>());
        Assert.Equal(8.5, f["stats"]!["mean"]!["mean"]!.GetValue<double>(), 6); // S1 12 and S3 5
        Assert.Equal(5.0, f["stats"]!["mean"]!["min"]!.GetValue<double>());
        Assert.Null(groups[2]!["stats"]!["mean"]); // S4 has no grade
        Assert.Equal(4, gr["overall"]!["subjects"]!.GetValue<long>());
        Assert.Equal(3, gr["overall"]!["stats"]!["mean"]!["n"]!.GetValue<long>());
        Assert.Equal(12.0, gr["overall"]!["stats"]!["mean"]!["median"]!.GetValue<double>(), 6);
        // A second dimension needs groupBy, a dimension column and a different one.
        body["groupBy2"] = "sex";
        Assert.Equal(HttpStatusCode.BadRequest, (await Join(body)).StatusCode); // the same as groupBy
        body["groupBy"] = "mean";
        Assert.Equal(HttpStatusCode.BadRequest, (await Join(body)).StatusCode);
        body["groupBy"] = "sex";
        body["groupBy2"] = "mean";
        Assert.Equal(HttpStatusCode.BadRequest, (await Join(body)).StatusCode); // not a dimension
        body.Remove("groupBy2");
        // A cohort needs groupBy and a numeric sort column; sorted by mean (the body's sort), S2 and S1 are the top two.
        body["groupBy"] = "sex";
        body["top"] = 2;
        using HttpResponseMessage cohortOk = await Join(body);
        Assert.Equal(HttpStatusCode.OK, cohortOk.StatusCode);
        JsonNode cohort = (await cohortOk.Content.ReadFromJsonAsync<JsonObject>())!["cohort"]!;
        Assert.Equal(2, cohort["subjects"]!.GetValue<long>());
        body["sort"] = "sex";
        Assert.Equal(HttpStatusCode.BadRequest, (await Join(body)).StatusCode); // not numeric
        body["sort"] = "mean";
        body["top"] = 101;
        Assert.Equal(HttpStatusCode.BadRequest, (await Join(body)).StatusCode);
        body.Remove("top");
        body["groupBy"] = "mean";
        Assert.Equal(HttpStatusCode.BadRequest, (await Join(body)).StatusCode);
        body.Remove("groupBy");
        body.Remove("subject");

        JsonArray wfs = r["workflows"]!.AsArray();
        JsonNode W(string id) => wfs.Single(w => w!["workflow"]!.GetValue<string>() == id)!;
        Assert.Equal((3L, 1L), (W(grades)["subjects"]!.GetValue<long>(), W(grades)["missing"]!.GetValue<long>()));
        Assert.Equal((2L, 2L), (W(incidents)["subjects"]!.GetValue<long>(), W(incidents)["missing"]!.GetValue<long>()));
        Assert.Equal((3L, 1L), (W(students)["subjects"]!.GetValue<long>(), W(students)["missing"]!.GetValue<long>()));

        // A day range keeps only 2026-12-02: S1's second grade; the others have no rows there.
        body["from"] = "2026-12-02";
        body["to"] = "2026-12-03";
        using HttpResponseMessage day = await Join(body);
        JsonObject d = (await day.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal(1, d["total"]!.GetValue<int>());
        Assert.Equal(8.0, d["items"]![0]!["values"]!["mean"]!.GetValue<double>());

        // Paging by subject.
        using HttpResponseMessage paged = await Join(new JsonObject
        {
            ["columns"] = new JsonArray(Col("incidents", incidents, "count")), ["pageSize"] = 1, ["page"] = 2,
        });
        JsonObject p = (await paged.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal(2, p["total"]!.GetValue<int>());
        Assert.Equal("S4", Assert.Single(p["items"]!.AsArray())!["subject"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_join_refuses_personal_fields_mixed_subject_fields_and_bad_columns()
    {
        const string a = "wf-join-a", b = "wf-join-b", c = "wf-join-c";
        await StoreSubject(a);
        await StoreSubject(b, subjectField: "pupil_id");
        await StoreSubject(c);

        async Task<HttpStatusCode> Code(params JsonObject[] columns) =>
            (await Join(new JsonObject { ["columns"] = new JsonArray([.. columns.Select(x => (JsonNode?)x)]) })).StatusCode;

        Assert.Equal(HttpStatusCode.BadRequest, await Code(Col("n", a, "dimension", "name")));
        Assert.Equal(HttpStatusCode.BadRequest, await Code(Col("x", a, "count"), Col("y", b, "count")));
        Assert.Equal(HttpStatusCode.BadRequest, await Code(Col("x", a, "count"), Col("y", "wf-join-unknown", "count")));
        Assert.Equal(HttpStatusCode.BadRequest, await Code(Col("x", a, "median", "grade")));
        Assert.Equal(HttpStatusCode.BadRequest, await Code(Col("x", a, "mean")));
        Assert.Equal(HttpStatusCode.BadRequest, await Code(Col("x", a, "count"), Col("x", c, "count")));
        Assert.Equal(HttpStatusCode.BadRequest, await Code());
        Assert.Equal(HttpStatusCode.OK, await Code(Col("x", a, "count"), Col("y", c, "mean", "grade")));
    }
}
