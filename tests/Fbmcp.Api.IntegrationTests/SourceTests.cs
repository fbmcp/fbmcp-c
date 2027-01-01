// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Fbmcp.Api.Core;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.IntegrationTests;

/// <summary>Workflows that read an API or a database: read leases and cursors.</summary>
public class SourceTests(ApiFactory api) : IClassFixture<ApiFactory>
{
    private static string NewRun() => Ids.NewUlid(DateTimeOffset.UtcNow);

    private static readonly JsonObject Db = new()
    {
        ["kind"] = "db",
        ["terminal"] = "T1",
        ["db"] = new JsonObject { ["driver"] = "sqlite", ["connection"] = "/data/x.db", ["table"] = "events", ["cursorColumn"] = "id" },
    };

    private static readonly JsonObject Plug = new()
    {
        ["kind"] = "plug",
        ["terminal"] = "Dubai",
        ["plug"] = new JsonObject { ["name"] = "dubai-dld", ["settings"] = new JsonObject { ["dataset"] = "sales" } },
    };

    private async Task Store(string id, bool source = true, JsonObject? reads = null)
    {
        JsonObject config = Helpers.Workflow(id);
        config["schemaVersion"] = 10;
        if (source)
        {
            config["source"] = (reads ?? Db).DeepClone();
        }
        using HttpClient portal = api.PortalClient("admin");
        using var req = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/workflows/{id}/config") { Content = JsonContent.Create(new { config }) };
        req.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
        HttpResponseMessage r = await portal.SendAsync(req);
        Assert.True(r.StatusCode == HttpStatusCode.OK, await r.Content.ReadAsStringAsync());
    }

    private static Task<HttpResponseMessage> Lease(HttpClient a, string wf, string runId) =>
        a.PostAsJsonAsync($"/workflows/{wf}/source/lease", new { runId });

    private static Task<HttpResponseMessage> Save(HttpClient a, string wf, string runId, string cursor, long? rows = null, string fingerprint = "fp1") =>
        a.PutAsJsonAsync($"/workflows/{wf}/source/cursor", new { runId, fingerprint, cursor, rows });

    private static async Task IngestRows(HttpClient a, string agent, string wf, string runId, int rows)
    {
        JsonObject[] detail = [.. Enumerable.Range(1, rows).Select(i =>
        {
            JsonObject r = Rows.Detail(agent, runId, $"r{i}", ts: null, line: i);
            r["workflow"] = wf;
            return r;
        })];
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/rows", Rows.Batch(0, detail))).StatusCode);
    }

    [Fact]
    public async Task The_workflow_list_says_what_a_workflow_reads()
    {
        await Store("wf-src-kind");
        await Store("wf-src-plug", reads: Plug);
        await Store("wf-src-none", source: false);
        using HttpClient portal = api.PortalClient("operator");
        JsonNode page = (await portal.GetFromJsonAsync<JsonNode>("/api/v1/workflows?PageSize=500"))!;
        JsonNode Of(string id) => page["items"]!.AsArray().Single(w => (string?)w!["id"] == id)!;
        Assert.Equal("db", (string?)Of("wf-src-kind")["source"]);
        Assert.Equal("plug", (string?)Of("wf-src-plug")["source"]);
        Assert.Null((string?)Of("wf-src-none")["source"]);
    }

    [Fact]
    public async Task A_run_takes_the_lease_saves_its_cursor_and_the_next_run_gets_it()
    {
        const string wf = "wf-src-round";
        await Store(wf);
        using HttpClient a = await api.IngestClient("src-a", wf);

        string first = NewRun();
        HttpResponseMessage lease = await Lease(a, wf, first);
        Assert.Equal(HttpStatusCode.OK, lease.StatusCode);
        JsonObject body = (await lease.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Null(body["cursor"]);
        Assert.True(body["leaseSeconds"]!.GetValue<int>() > 0);

        await IngestRows(a, "src-a", wf, first, 2);
        Assert.Equal(HttpStatusCode.NoContent, (await Save(a, wf, first, "i:2", rows: 2)).StatusCode);

        string second = NewRun();
        JsonObject next = (await (await Lease(a, wf, second)).Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal("i:2", next["cursor"]!["cursor"]!.GetValue<string>());
        Assert.Equal("fp1", next["cursor"]!["fingerprint"]!.GetValue<string>());
        Assert.Equal(first, next["cursor"]!["runId"]!.GetValue<string>());
    }

    [Fact]
    public async Task Another_run_waits_for_the_lease_even_of_the_same_agent()
    {
        const string wf = "wf-src-busy";
        await Store(wf);
        using HttpClient a = await api.IngestClient("src-b1", wf);
        using HttpClient b = await api.IngestClient("src-b2", wf);
        string runA = NewRun();
        Assert.Equal(HttpStatusCode.OK, (await Lease(a, wf, runA)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Lease(b, wf, NewRun())).StatusCode);
        // `fbmcp run` next to `fbmcp serve`: the same agent id, another run.
        Assert.Equal(HttpStatusCode.Conflict, (await Lease(a, wf, NewRun())).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Lease(a, wf, runA)).StatusCode); // The holder renews.

        // Another run's release changes nothing; the holder's frees it.
        Assert.Equal(HttpStatusCode.NoContent, (await b.DeleteAsync($"/workflows/{wf}/source/lease?runId={NewRun()}")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Lease(b, wf, NewRun())).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await a.DeleteAsync($"/workflows/{wf}/source/lease?runId={runA}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Lease(b, wf, NewRun())).StatusCode);
    }

    [Fact]
    public async Task An_expired_lease_goes_to_another_agent_and_the_old_run_cannot_save()
    {
        const string wf = "wf-src-expired";
        await Store(wf);
        using HttpClient a = await api.IngestClient("src-e1", wf);
        using HttpClient b = await api.IngestClient("src-e2", wf);
        string runA = NewRun();
        Assert.Equal(HttpStatusCode.OK, (await Lease(a, wf, runA)).StatusCode);
        await api.WithDb(db => db.SourceCursors.Where(c => c.WorkflowId == wf)
            .ExecuteUpdateAsync(x => x.SetProperty(c => c.LeaseUntil, DateTimeOffset.UtcNow.AddMinutes(-1))));
        Assert.Equal(HttpStatusCode.OK, (await Lease(b, wf, NewRun())).StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await Save(a, wf, runA, "i:9")).StatusCode);
    }

    [Fact]
    public async Task The_cursor_waits_for_every_row_and_moves_on_with_each_read()
    {
        const string wf = "wf-src-rows";
        await Store(wf);
        using HttpClient a = await api.IngestClient("src-r", wf);
        using HttpClient b = await api.IngestClient("src-r2", wf);
        string first = NewRun();
        Assert.Equal(HttpStatusCode.OK, (await Lease(a, wf, first)).StatusCode);
        await IngestRows(a, "src-r", wf, first, 1);
        Assert.Equal(HttpStatusCode.Conflict, (await Save(a, wf, first, "i:5", rows: 3)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Save(a, wf, first, "i:5", rows: 1)).StatusCode);
        // A retry of a stored save (its first answer was lost) is fine.
        Assert.Equal(HttpStatusCode.NoContent, (await Save(a, wf, first, "i:5", rows: 1)).StatusCode);

        // The next read, by another agent whose clock runs behind: its run id sorts first, and its cursor still counts.
        string second = Ids.NewUlid(DateTimeOffset.UtcNow.AddMinutes(-5));
        Assert.Equal(HttpStatusCode.OK, (await Lease(b, wf, second)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Save(b, wf, second, "i:8")).StatusCode);
        SourceCursor c = await api.WithDb(db => db.SourceCursors.AsNoTracking().SingleAsync(x => x.WorkflowId == wf));
        Assert.Equal("i:8", c.Cursor);
        Assert.Null(c.LeaseRunId);
    }

    [Fact]
    public async Task Only_a_served_source_workflow_has_a_lease()
    {
        await Store("wf-src-files", source: false);
        await Store("wf-src-other");
        using HttpClient a = await api.IngestClient("src-x", "wf-src-files");
        Assert.Equal(HttpStatusCode.BadRequest, (await Lease(a, "wf-src-files", NewRun())).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Lease(a, "wf-src-other", NewRun())).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Lease(a, "wf-src-files", "not-a-ulid")).StatusCode);
    }

    [Fact]
    public async Task Admins_see_and_reset_the_cursor()
    {
        const string wf = "wf-src-reset";
        await Store(wf);
        using HttpClient a = await api.IngestClient("src-o", wf);
        string run = NewRun();
        await Lease(a, wf, run);
        Assert.Equal(HttpStatusCode.NoContent, (await Save(a, wf, run, "i:7")).StatusCode);

        using HttpClient op = api.PortalClient("operator");
        Assert.Equal(HttpStatusCode.Forbidden, (await op.GetAsync($"/api/v1/workflows/{wf}/source")).StatusCode);
        using HttpClient admin = api.PortalClient("admin");
        string reading = NewRun();
        await Lease(a, wf, reading);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.DeleteAsync($"/api/v1/workflows/{wf}/source/cursor")).StatusCode);
        await a.DeleteAsync($"/workflows/{wf}/source/lease?runId={reading}");
        JsonObject state = (await admin.GetFromJsonAsync<JsonObject>($"/api/v1/workflows/{wf}/source"))!;
        Assert.Equal("i:7", state["cursor"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/v1/workflows/{wf}/source/cursor")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.DeleteAsync($"/api/v1/workflows/{wf}/source/cursor")).StatusCode);
        JsonObject next = (await (await Lease(a, wf, NewRun())).Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Null(next["cursor"]);
    }

    [Fact]
    public async Task Work_for_a_source_workflow_takes_no_archives()
    {
        await Store("wf-src-work");
        await Store("wf-src-work-files", source: false);
        using HttpClient op = api.PortalClient("operator");
        Assert.Equal(HttpStatusCode.Created, (await op.PostAsJsonAsync("/api/v1/work", new { workflowId = "wf-src-work" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await op.PostAsJsonAsync("/api/v1/work", new { workflowId = "wf-src-work", archives = new[] { "/a.zip" } })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await op.PostAsJsonAsync("/api/v1/work", new { workflowId = "wf-src-work-files" })).StatusCode);
    }

    [Fact]
    public async Task A_run_report_keeps_the_source_block()
    {
        const string wf = "wf-src-report";
        await Store(wf);
        using HttpClient a = await api.IngestClient("src-rep", wf);
        string run = NewRun();
        var body = new JsonObject
        {
            ["run_id"] = run,
            ["instance"] = "src-rep",
            ["workflow"] = wf,
            ["status"] = "succeeded",
            ["started_at"] = DateTimeOffset.UtcNow.AddSeconds(-2).ToString("O"),
            ["finished_at"] = DateTimeOffset.UtcNow.ToString("O"),
            ["stats"] = new JsonObject { ["rows"] = 0 },
            ["source"] = new JsonObject
            {
                ["kind"] = "api",
                ["name"] = "https://api.test/v1/x",
                ["status"] = "Ok",
                ["pages"] = 3,
                ["recordsSeen"] = 10,
                ["resumed"] = true,
                ["cursorSaved"] = true,
                ["secret"] = "dropped",
            },
        };
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/runs", body)).StatusCode);
        string result = (await api.WithDb(db => db.Runs.AsNoTracking().SingleAsync(r => r.RunId == run))).Result!;
        JsonObject source = JsonNode.Parse(result)!["source"]!.AsObject();
        Assert.Equal(3, source["pages"]!.GetValue<long>());
        Assert.True(source["cursorSaved"]!.GetValue<bool>());
        Assert.Null(source["secret"]);
    }
}
