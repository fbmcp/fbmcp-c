// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Fbmcp.Api.Core;
using Fbmcp.Api.Core.Runs;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Fbmcp.Api.IntegrationTests;

/// <summary>Snapshot workflows: a committed run replaces the earlier ones (docs/features/datasets.md).</summary>
public class SnapshotTests(ApiFactory api) : IClassFixture<ApiFactory>
{
    private static string NewRun() => Ids.NewUlid(DateTimeOffset.UtcNow);

    private async Task Store(string id, string mode = "snapshot")
    {
        JsonObject config = Helpers.Workflow(id);
        config["schemaVersion"] = 4;
        config["dataset"] = new JsonObject { ["shape"] = "records", ["mode"] = mode };
        using HttpClient portal = api.PortalClient("operator");
        using var req = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/workflows/{id}/config") { Content = JsonContent.Create(new { config }) };
        req.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
        Assert.Equal(HttpStatusCode.OK, (await portal.SendAsync(req)).StatusCode);
    }

    /// <summary>Stores <paramref name="rows"/> rows and one summary row of a run.</summary>
    private static async Task Ingest(HttpClient a, string agent, string workflow, string runId, int rows)
    {
        JsonObject[] detail = [.. Enumerable.Range(1, rows).Select(i =>
        {
            JsonObject r = Rows.Detail(agent, runId, $"STU-{i},GP", ts: null, line: i, attrs: new JsonObject { ["student_id"] = $"STU-{i}" });
            r["workflow"] = workflow;
            return r;
        })];
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/rows", Rows.Batch(0, detail))).StatusCode);
        JsonObject summary = Rows.Summary(agent, runId, "T42", rows);
        summary["workflow"] = workflow;
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/summaries", Rows.Batch(0, summary))).StatusCode);
    }

    private static async Task<HttpStatusCode> End(HttpClient a, string agent, string workflow, string runId, string outcome, long? rows = null) =>
        (await a.PostAsJsonAsync("/ingest/snapshots", new JsonObject
        {
            ["run_id"] = runId, ["instance"] = agent, ["workflow"] = workflow, ["outcome"] = outcome, ["rows"] = rows,
        })).StatusCode;

    private async Task<long> RowTotal(string workflow)
    {
        using HttpClient viewer = api.PortalClient("viewer");
        return (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/rows?workflow={workflow}"))!["total"]!.GetValue<long>();
    }

    private Task<Dictionary<string, string?>> States(string workflow) =>
        api.WithDb(db => db.Runs.AsNoTracking().Where(r => r.WorkflowId == workflow).ToDictionaryAsync(r => r.RunId, r => r.Snapshot));

    private async Task<long> MatchedTotal(string workflow)
    {
        using HttpClient viewer = api.PortalClient("viewer");
        JsonArray totals = (await viewer.GetFromJsonAsync<JsonArray>($"/api/v1/summaries/totals?workflow={workflow}&by=workflow"))!;
        return totals.Sum(t => t!["matched"]!.GetValue<long>());
    }

    private Task<int> SummaryRows(string runId) => api.WithDb(db => db.RunSummaries.CountAsync(s => s.RunId == runId));

    [Fact]
    public async Task A_commit_replaces_the_earlier_runs()
    {
        const string wf = "wf-snap-replace";
        await Store(wf);
        using HttpClient a = await api.IngestClient("snap-a", wf);
        string first = NewRun();
        await Ingest(a, "snap-a", wf, first, 2);
        Assert.Equal(HttpStatusCode.NoContent, await End(a, "snap-a", wf, first, "commit", 2));
        Assert.Equal(2, await RowTotal(wf));

        string second = NewRun();
        await Ingest(a, "snap-a", wf, second, 3);
        Assert.Equal(5, await RowTotal(wf)); // Until it commits, both runs show.
        Assert.Equal(5, await MatchedTotal(wf));
        Assert.Equal(HttpStatusCode.NoContent, await End(a, "snap-a", wf, second, "commit", 3));
        Assert.Equal(HttpStatusCode.NoContent, await End(a, "snap-a", wf, second, "commit", 3)); // A retry changes nothing.

        Assert.Equal(3, await RowTotal(wf));
        Assert.Equal(3, await MatchedTotal(wf)); // Through the API, so no answer is served from before the commit.
        Assert.Equal(0, await SummaryRows(first));
        Assert.Equal(1, await SummaryRows(second));
        Dictionary<string, string?> states = await States(wf);
        Assert.Equal(SnapshotStates.Superseded, states[first]);
        Assert.Equal(SnapshotStates.Committed, states[second]);

        using HttpClient viewer = api.PortalClient("viewer");
        JsonArray workflows = (await viewer.GetFromJsonAsync<JsonObject>("/api/v1/workflows?pageSize=200"))!["items"]!.AsArray();
        JsonObject snapshot = workflows.Single(w => w!["id"].S() == wf)!["snapshot"]!.AsObject();
        Assert.Equal(second, snapshot["runId"].S());
        Assert.Equal(3, snapshot["rows"]!.GetValue<long>());
    }

    [Fact]
    public async Task A_commit_with_rows_missing_is_refused()
    {
        const string wf = "wf-snap-count";
        await Store(wf);
        using HttpClient a = await api.IngestClient("snap-b", wf);
        string run = NewRun();
        await Ingest(a, "snap-b", wf, run, 2);
        Assert.Equal(HttpStatusCode.Conflict, await End(a, "snap-b", wf, run, "commit", 5));
        Assert.Null((await States(wf))[run]);
    }

    [Fact]
    public async Task An_abort_drops_the_run_and_keeps_the_last_snapshot()
    {
        const string wf = "wf-snap-abort";
        await Store(wf);
        using HttpClient a = await api.IngestClient("snap-c", wf);
        string kept = NewRun();
        await Ingest(a, "snap-c", wf, kept, 2);
        Assert.Equal(HttpStatusCode.NoContent, await End(a, "snap-c", wf, kept, "commit", 2));

        string failed = NewRun();
        await Ingest(a, "snap-c", wf, failed, 4);
        Assert.Equal(HttpStatusCode.NoContent, await End(a, "snap-c", wf, failed, "abort"));
        Assert.Equal(2, await RowTotal(wf));
        Assert.Equal(0, await SummaryRows(failed));
        Assert.Equal(SnapshotStates.Aborted, (await States(wf))[failed]);
        Assert.Equal(HttpStatusCode.BadRequest, await End(a, "snap-c", wf, kept, "abort"));
    }

    [Fact]
    public async Task An_older_run_that_commits_late_is_superseded()
    {
        const string wf = "wf-snap-late";
        await Store(wf);
        using HttpClient a = await api.IngestClient("snap-d", wf);
        string older = Ids.NewUlid(DateTimeOffset.UtcNow.AddMinutes(-5));
        string newer = NewRun();
        await Ingest(a, "snap-d", wf, older, 2);
        await Ingest(a, "snap-d", wf, newer, 3);
        Assert.Equal(HttpStatusCode.NoContent, await End(a, "snap-d", wf, newer, "commit", 3));
        Assert.Equal(HttpStatusCode.NoContent, await End(a, "snap-d", wf, older, "commit", 2));
        Assert.Equal(3, await RowTotal(wf));
        Assert.Equal(SnapshotStates.Superseded, (await States(wf))[older]);
    }

    [Fact]
    public async Task A_run_that_never_ends_is_cleaned_up()
    {
        const string wf = "wf-snap-stale";
        await Store(wf);
        using HttpClient a = await api.IngestClient("snap-e", wf);
        string committed = NewRun();
        await Ingest(a, "snap-e", wf, committed, 1);
        Assert.Equal(HttpStatusCode.NoContent, await End(a, "snap-e", wf, committed, "commit", 1));
        string stuck = NewRun();
        await Ingest(a, "snap-e", wf, stuck, 2);

        int cleaned = await api.WithScope(sp => sp.GetRequiredService<Snapshots>().CleanStaleAsync(DateTimeOffset.UtcNow.AddMinutes(1), default));
        Assert.True(cleaned >= 1);
        Assert.Equal(1, await RowTotal(wf));
        Assert.Equal(SnapshotStates.Aborted, (await States(wf))[stuck]);
    }

    [Fact]
    public async Task Rows_that_reach_an_aborted_run_late_are_cleaned_up()
    {
        const string wf = "wf-snap-late-rows";
        await Store(wf);
        using HttpClient a = await api.IngestClient("snap-g", wf);
        string committed = NewRun();
        await Ingest(a, "snap-g", wf, committed, 1);
        Assert.Equal(HttpStatusCode.NoContent, await End(a, "snap-g", wf, committed, "commit", 1));
        string aborted = NewRun();
        Assert.Equal(HttpStatusCode.NoContent, await End(a, "snap-g", wf, aborted, "abort"));
        await Ingest(a, "snap-g", wf, aborted, 2); // A request that was still in flight.
        Assert.Equal(3, await RowTotal(wf));

        await api.WithScope(sp => sp.GetRequiredService<Snapshots>().CleanStaleAsync(DateTimeOffset.UtcNow.AddHours(-1), default));
        Assert.Equal(1, await RowTotal(wf));
        Assert.Equal(0, await SummaryRows(aborted));
    }

    [Fact]
    public async Task Only_snapshot_workflows_and_their_own_agent_may_end_a_snapshot()
    {
        const string wf = "wf-snap-append";
        await Store(wf, mode: "append");
        using HttpClient a = await api.IngestClient("snap-f", wf);
        string run = NewRun();
        await Ingest(a, "snap-f", wf, run, 1);
        Assert.Equal(HttpStatusCode.BadRequest, await End(a, "snap-f", wf, run, "commit", 1));
        Assert.Equal(HttpStatusCode.Forbidden, await End(a, "someone-else", wf, run, "commit", 1));
        Assert.Equal(HttpStatusCode.BadRequest, await End(a, "snap-f", wf, run, "keep"));
    }
}
