// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Fbmcp.Api.Core.Work;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Fbmcp.Api.IntegrationTests;

public class WorkTests(ApiFactory api) : IClassFixture<ApiFactory>
{
    private async Task<IReadOnlyList<(string Id, string Status)>> Expire() =>
        await api.WithScope(sp => sp.GetRequiredService<WorkService>().ExpireLeasesAsync(default));

    [Fact]
    public async Task Work_goes_poll_claim_renew_cancel()
    {
        using HttpClient a = await api.AgentClient("w-a");
        await Helpers.CreateWorkflow(api, "wf-flow");
        await Helpers.Register(a, "w-a", "s", "wf-flow");
        using HttpClient portal = api.PortalClient("operator");
        JsonObject created = await Helpers.CreateWork(portal, "wf-flow");
        string workId = created["workId"].S();
        Assert.Equal(["parse.parser"], created["setNames"]!.AsArray().Select(x => x.S()));

        JsonObject item = (await Helpers.Poll(a, "w-a"))!;
        Assert.Equal(workId, item["workId"].S());
        Assert.Equal("parse.parser=jsonl", item["sets"]![0].S()); // The agent gets the values; the portal never shows them.
        Assert.Equal("alice", item["requestedBy"].S());

        (HttpStatusCode code, JsonObject? lease) = await Helpers.Claim(a, "w-a", workId);
        Assert.Equal(HttpStatusCode.OK, code);
        Assert.Equal(60, lease!["leaseSeconds"]!.GetValue<int>());

        // A retried claim from the same agent gets a fresh lease.
        (code, JsonObject? again) = await Helpers.Claim(a, "w-a", workId);
        Assert.Equal(HttpStatusCode.OK, code);
        Assert.NotEqual(lease["leaseId"].S(), again!["leaseId"].S());

        using HttpResponseMessage oldLease = await a.PostAsJsonAsync($"/work/{workId}/lease", new { agentId = "w-a", leaseId = lease["leaseId"].S() });
        Assert.Equal(HttpStatusCode.Conflict, oldLease.StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await portal.PostAsync($"/api/v1/work/{workId}/cancel", null)).StatusCode);
        JsonObject renewed = (await (await a.PostAsJsonAsync($"/work/{workId}/lease", new { agentId = "w-a", leaseId = again["leaseId"].S(), runId = "01JD00000000000000000000AA" }))
            .Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.True(renewed["cancelRequested"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Another_agent_cannot_take_claimed_or_offered_work()
    {
        using HttpClient a = await api.AgentClient("x-a");
        using HttpClient b = await api.AgentClient("x-b");
        await Helpers.CreateWorkflow(api, "wf-x");
        await Helpers.Register(a, "x-a", "s", "wf-x");
        await Helpers.Register(b, "x-b", "s", "wf-x");
        string workId = (await Helpers.CreateWork(api.PortalClient("operator"), "wf-x"))["workId"].S();

        Assert.Equal(workId, (await Helpers.Poll(a, "x-a"))!["workId"].S());
        Assert.Null(await Helpers.Poll(b, "x-b")); // Offered to x-a for now.
        Assert.Equal(HttpStatusCode.Conflict, (await Helpers.Claim(b, "x-b", workId)).Status);
        Assert.Equal(HttpStatusCode.OK, (await Helpers.Claim(a, "x-a", workId)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await Helpers.Claim(b, "x-b", workId)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Helpers.Claim(b, "x-b", "no-such-work")).Status);
    }

    [Fact]
    public async Task Targeted_work_goes_only_to_its_agent()
    {
        using HttpClient a = await api.AgentClient("t-a");
        using HttpClient b = await api.AgentClient("t-b");
        await Helpers.CreateWorkflow(api, "wf-t");
        await Helpers.Register(a, "t-a", "s", "wf-t");
        await Helpers.Register(b, "t-b", "s", "wf-t");
        string workId = (await Helpers.CreateWork(api.PortalClient("operator"), "wf-t", target: "t-b"))["workId"].S();
        Assert.Null(await Helpers.Poll(a, "t-a"));
        Assert.Equal(HttpStatusCode.Conflict, (await Helpers.Claim(a, "t-a", workId)).Status);
        Assert.Equal(workId, (await Helpers.Poll(b, "t-b"))!["workId"].S());
    }

    [Fact]
    public async Task Work_for_a_workflow_the_agent_does_not_run_is_not_offered()
    {
        using HttpClient a = await api.AgentClient("n-a");
        await Helpers.CreateWorkflow(api, "wf-n1");
        await Helpers.CreateWorkflow(api, "wf-n2");
        await Helpers.Register(a, "n-a", "s", "wf-n1");
        await Helpers.CreateWork(api.PortalClient("operator"), "wf-n2");
        Assert.Null(await Helpers.Poll(a, "n-a", wait: 1)); // Also shows the long-poll ends with 204.
    }

    [Fact]
    public async Task Expired_leases_come_back_to_the_last_claimer_first_and_end_abandoned()
    {
        using HttpClient a = await api.AgentClient("e-a");
        using HttpClient b = await api.AgentClient("e-b");
        await Helpers.CreateWorkflow(api, "wf-e");
        await Helpers.Register(a, "e-a", "s", "wf-e");
        await Helpers.Register(b, "e-b", "s", "wf-e");
        string workId = (await Helpers.CreateWork(api.PortalClient("operator"), "wf-e"))["workId"].S();

        for (int attempt = 1; attempt <= 3; attempt++)
        {
            Assert.Equal(workId, (await Helpers.Poll(a, "e-a"))!["workId"].S());
            Assert.Equal(HttpStatusCode.OK, (await Helpers.Claim(a, "e-a", workId)).Status);
            api.Time.Offset += TimeSpan.FromSeconds(61);
            IReadOnlyList<(string Id, string Status)> expired = await Expire();
            Assert.Contains((workId, attempt < 3 ? WorkStatus.Pending : WorkStatus.Abandoned), expired);
            if (attempt < 3)
            {
                Assert.Null(await Helpers.Poll(b, "e-b")); // Kept for e-a, which may only have lost its result.
            }
        }
        WorkItem w = await api.WithDb(db => db.WorkItems.AsNoTracking().FirstAsync(x => x.WorkId == workId));
        Assert.Equal(3, w.Attempts);
        Assert.Equal(HttpStatusCode.Conflict, (await Helpers.Claim(a, "e-a", workId)).Status);

        using HttpResponseMessage retry = await api.PortalClient("operator").PostAsync($"/api/v1/work/{workId}/retry", null);
        Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
    }

    [Fact]
    public async Task Concurrent_polls_never_get_the_same_item()
    {
        string[] agents = ["c-1", "c-2", "c-3", "c-4", "c-5", "c-6"];
        var clients = new List<HttpClient>();
        foreach (string id in agents)
        {
            clients.Add(await api.AgentClient(id));
        }
        await Helpers.CreateWorkflow(api, "wf-c");
        for (int i = 0; i < agents.Length; i++)
        {
            await Helpers.Register(clients[i], agents[i], "s", "wf-c");
        }
        using HttpClient portal = api.PortalClient("operator");
        for (int i = 0; i < 4; i++)
        {
            await Helpers.CreateWork(portal, "wf-c");
        }
        JsonObject?[] got = await Task.WhenAll(agents.Select((id, i) => Helpers.Poll(clients[i], id)));
        List<string> ids = got.Where(x => x is not null).Select(x => x!["workId"].S()).ToList();
        Assert.Equal(4, ids.Count);
        Assert.Equal(4, ids.Distinct().Count());
        clients.ForEach(c => c.Dispose());
    }

    [Fact]
    public async Task Creating_work_twice_with_one_request_id_gives_one_item()
    {
        using HttpClient a = await api.AgentClient("r-a");
        await Helpers.CreateWorkflow(api, "wf-r");
        using HttpClient portal = api.PortalClient("operator");
        JsonObject one = await Helpers.CreateWork(portal, "wf-r", requestId: "req-1");
        JsonObject two = await Helpers.CreateWork(portal, "wf-r", requestId: "req-1");
        Assert.Equal(one["workId"].S(), two["workId"].S());
    }

    [Fact]
    public async Task Viewers_read_and_operators_change()
    {
        using HttpClient viewer = api.PortalClient("viewer");
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("/api/v1/work")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync("/api/v1/work", new { workflowId = "x", archives = new[] { "a" } })).StatusCode);
        using HttpClient nobody = api.PortalClient();
        Assert.Equal(HttpStatusCode.Forbidden, (await nobody.GetAsync("/api/v1/work")).StatusCode);
        using HttpClient op = api.PortalClient("operator");
        Assert.Equal(HttpStatusCode.Forbidden, (await op.PostAsJsonAsync("/api/v1/agents", new { id = "z" })).StatusCode);
        JsonObject me = (await op.GetFromJsonAsync<JsonObject>("/api/v1/me"))!;
        Assert.Equal("alice", me["name"].S());
        Assert.Equal("operator", me["roles"]![0].S());
    }
}
