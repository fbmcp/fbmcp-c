// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Auth.Identity;
using Fbmcp.Auth.Tests;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Fbmcp.Auth;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Fbmcp.Api.IntegrationTests;

public class AgentApiTests(ApiFactory api) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task Tokens_are_checked_on_every_agent_call()
    {
        using HttpClient none = api.Outside();
        Assert.Equal(HttpStatusCode.Unauthorized, (await none.GetAsync("/workflows/wf/config")).StatusCode);

        using HttpClient bad = api.Outside();
        bad.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "fbc_not-a-token");
        Assert.Equal(HttpStatusCode.Unauthorized, (await bad.GetAsync("/workflows/wf/config")).StatusCode);

        using HttpClient key = await api.AgentClient("auth-key", apiKeyHeader: true);
        await Helpers.Register(key, "auth-key", "s", "nothing-here");
        Assert.Equal(HttpStatusCode.NotFound, (await key.GetAsync("/workflows/nothing-here/config")).StatusCode);

        // A portal token is not an agent token, and the other way round.
        using HttpClient portal = api.PortalClient("admin");
        Assert.Equal(HttpStatusCode.Forbidden, (await portal.GetAsync("/workflows/wf/config")).StatusCode);
        portal.DefaultRequestHeaders.Add(TestCaller.Header, ServiceNames.Proxy);
        Assert.Equal(HttpStatusCode.Unauthorized, (await portal.GetAsync("/workflows/wf/config")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await key.GetAsync("/api/v1/workflows")).StatusCode);
    }

    [Fact]
    public async Task The_sign_in_service_is_never_asked_about_an_agent_token()
    {
        string token = await api.NewAgentToken("auth-not-asked");
        using HttpClient agent = api.Outside();
        agent.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        await Helpers.Register(agent, "auth-not-asked", "s", "nothing-here");
        Assert.Equal(HttpStatusCode.NotFound, (await agent.GetAsync("/workflows/nothing-here/config")).StatusCode);

        // On the portal's paths a good agent token is worth as much as none.
        Assert.Equal(HttpStatusCode.Unauthorized, (await agent.GetAsync("/api/v1/workflows")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await agent.GetAsync("/openapi/operator.json")).StatusCode);

        var auth = (TestAuthApiClient)api.Services.GetRequiredService<AuthApiClient>();
        Assert.DoesNotContain(auth.Asked, t => t.StartsWith("fbc_", StringComparison.Ordinal));

        // Portal users are still checked there.
        int before = auth.Asked.Count;
        using HttpClient portal = api.PortalClient("viewer");
        Assert.Equal(HttpStatusCode.OK, (await portal.GetAsync("/api/v1/workflows")).StatusCode);
        Assert.True(auth.Asked.Count > before);
    }

    [Fact]
    public async Task Revoked_tokens_and_disabled_agents_are_refused()
    {
        string token = await api.NewAgentToken("auth-revoke");
        using HttpClient c = api.Outside();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        await Helpers.Register(c, "auth-revoke", "s", "x");
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync("/workflows/x/config")).StatusCode);

        using HttpClient admin = api.PortalClient("admin");
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync("/api/v1/agents/auth-revoke/disable", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await c.GetAsync("/workflows/x/config")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync("/api/v1/agents/auth-revoke/enable", null)).StatusCode);

        Guid id = await api.WithDb(db => db.AgentCredentials.Where(x => x.AgentId == "auth-revoke").Select(x => x.Id).FirstAsync());
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync($"/api/v1/credentials/{id}/revoke", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.GetAsync("/workflows/x/config")).StatusCode);
    }

    [Fact]
    public async Task Agent_tokens_expire_after_90_days_by_default_and_a_year_at_most()
    {
        using HttpClient admin = api.PortalClient("admin");
        Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync("/api/v1/agents", new { id = "expiring", displayName = "x" })).StatusCode);

        HttpResponseMessage created = await admin.PostAsJsonAsync("/api/v1/agents/expiring/credentials", new { name = "default" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        DateTimeOffset? expires = await api.WithDb(db => db.AgentCredentials.Where(x => x.AgentId == "expiring").Select(x => x.ExpiresAt).FirstAsync());
        Assert.NotNull(expires);
        Assert.InRange(expires!.Value - DateTimeOffset.UtcNow, TimeSpan.FromDays(89), TimeSpan.FromDays(90));

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/v1/agents/expiring/credentials",
            new { name = "forever", expiresAt = DateTimeOffset.UtcNow.AddYears(5) })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/v1/agents/expiring/credentials",
            new { name = "past", expiresAt = DateTimeOffset.UtcNow.AddDays(-1) })).StatusCode);
    }

    [Fact]
    public async Task An_agent_cannot_act_as_another()
    {
        using HttpClient a = await api.AgentClient("me-agent");
        Assert.Equal(HttpStatusCode.Forbidden, (await a.PostAsJsonAsync("/agents/other-agent/register", new { agentId = "other-agent", sessionId = "s" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await a.GetAsync("/agents/other-agent/work?wait=0")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await a.PostAsJsonAsync("/work/w1/claim", new { agentId = "other-agent" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await a.PostAsJsonAsync("/audit/batches", new { agentId = "other-agent", entries = Array.Empty<object>() })).StatusCode);
    }

    /// <summary>The status, the state it tells, and how long the poll took.</summary>
    private static async Task<(HttpStatusCode Status, string? State, TimeSpan Took)> PollConfigs(HttpClient agent, string agentId, string? configs, int wait)
    {
        long began = System.Diagnostics.Stopwatch.GetTimestamp();
        using HttpResponseMessage r = await agent.GetAsync($"/agents/{agentId}/work?wait={wait}{(configs is null ? "" : "&configs=" + configs)}");
        return (r.StatusCode, r.Headers.TryGetValues("X-Fbmcp-Configs", out var v) ? v.Single() : null, System.Diagnostics.Stopwatch.GetElapsedTime(began));
    }

    [Fact]
    public async Task A_poll_ends_when_a_config_or_the_assigned_workflows_change()
    {
        string etag = await Helpers.CreateWorkflow(api, "news-a");
        await Helpers.CreateWorkflow(api, "news-b");
        using HttpClient a = await api.AgentClient("news-agent");
        await Helpers.Register(a, "news-agent", "s1", "news-a", "news-none");
        var list = (await a.GetFromJsonAsync<System.Text.Json.Nodes.JsonObject>("/agents/news-agent/workflows"))!;
        Assert.Equal((1, 0), ((int)list["revisions"]!["news-a"]!, (int)list["revisions"]!["news-none"]!));
        string state = (string)list["state"]!;

        // The same state on both calls: the poll waits its whole time.
        var quiet = await PollConfigs(a, "news-agent", state, 1);
        Assert.Equal((HttpStatusCode.NoContent, state), (quiet.Status, quiet.State));
        Assert.True(quiet.Took > TimeSpan.FromMilliseconds(900));
        // An agent that has nothing yet is told at once.
        Assert.True((await PollConfigs(a, "news-agent", "", 20)).Took < TimeSpan.FromSeconds(5));

        Task<(HttpStatusCode, string? State, TimeSpan Took)> open = PollConfigs(a, "news-agent", state, 20);
        await Task.Delay(300);
        using HttpClient portal = api.PortalClient("admin");
        using var put = new HttpRequestMessage(HttpMethod.Put, "/api/v1/workflows/news-a/config");
        System.Text.Json.Nodes.JsonObject changed = Helpers.Workflow("news-a");
        changed["description"] = "changed";
        put.Content = JsonContent.Create(new { config = changed });
        put.Headers.TryAddWithoutValidation("If-Match", etag);
        Assert.Equal(HttpStatusCode.OK, (await portal.SendAsync(put)).StatusCode);
        var told = await open;
        Assert.NotEqual(state, told.State);
        Assert.True(told.Took < TimeSpan.FromSeconds(10));
        list = (await a.GetFromJsonAsync<System.Text.Json.Nodes.JsonObject>("/agents/news-agent/workflows"))!;
        Assert.Equal((2, told.State), ((int)list["revisions"]!["news-a"]!, (string)list["state"]!));

        open = PollConfigs(a, "news-agent", told.State, 20);
        await Task.Delay(300);
        await api.WithDb(db => db.Agents.Where(x => x.Id == "news-agent").ExecuteUpdateAsync(u => u.SetProperty(x => x.Workflows, new List<string> { "news-a", "news-b" })));
        var assigned = await open;
        Assert.NotEqual(told.State, assigned.State);
        Assert.True(assigned.Took < TimeSpan.FromSeconds(10));
        // Work is offered first, with the state beside it.
        await Helpers.CreateWork(portal, "news-b");
        var work = await PollConfigs(a, "news-agent", state, 0);
        Assert.Equal((HttpStatusCode.OK, assigned.State), (work.Status, work.State));
    }

    [Fact]
    public async Task A_second_active_session_is_refused_and_a_quiet_one_is_not()
    {
        using HttpClient a = await api.AgentClient("session-agent");
        await Helpers.Register(a, "session-agent", "s1");
        await Helpers.Register(a, "session-agent", "s1"); // A retry of the same process.
        Assert.Equal(HttpStatusCode.Conflict,
            (await a.PostAsJsonAsync("/agents/session-agent/register", new { agentId = "session-agent", sessionId = "s2" })).StatusCode);

        api.Time.Offset += TimeSpan.FromSeconds(91); // The first session went quiet.
        try
        {
            await Helpers.Register(a, "session-agent", "s2");
        }
        finally
        {
            api.Time.Offset -= TimeSpan.FromSeconds(91);
        }
    }

    [Fact]
    public async Task Agents_cannot_store_configs()
    {
        using HttpClient a = await api.AgentClient("push-agent");
        await Helpers.Register(a, "push-agent", "s", "push-wf");
        using var put = new HttpRequestMessage(HttpMethod.Put, "/workflows/push-wf/config") { Content = JsonContent.Create(new { config = Helpers.Workflow("push-wf") }) };
        put.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await a.SendAsync(put)).StatusCode);
        Assert.Equal(0, await api.WithDb(db => db.WorkflowRevisions.CountAsync(r => r.WorkflowId == "push-wf")));
    }

    [Fact]
    public async Task Agents_read_only_the_configs_of_workflows_they_registered()
    {
        await Helpers.CreateWorkflow(api, "mine-wf");
        await Helpers.CreateWorkflow(api, "theirs-wf");
        using HttpClient a = await api.AgentClient("scope-agent");
        await Helpers.Register(a, "scope-agent", "s", "mine-wf");
        Assert.Equal(HttpStatusCode.OK, (await a.GetAsync("/workflows/mine-wf/config")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await a.GetAsync("/workflows/mine-wf/config/1")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await a.GetAsync("/workflows/theirs-wf/config")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await a.GetAsync("/workflows/theirs-wf/config/1")).StatusCode);
    }

    [Fact]
    public async Task Agents_cannot_claim_work_of_a_workflow_they_did_not_register()
    {
        await Helpers.CreateWorkflow(api, "claim-wf");
        using HttpClient a = await api.AgentClient("claim-agent");
        await Helpers.Register(a, "claim-agent", "s", "other-wf");
        string workId = (await Helpers.CreateWork(api.PortalClient("operator"), "claim-wf"))["workId"].S();
        Assert.Equal(HttpStatusCode.Conflict, (await Helpers.Claim(a, "claim-agent", workId)).Status);
    }
}

public class OperatorConfigTests(ApiFactory api) : IClassFixture<ApiFactory>
{
    private static HttpRequestMessage Put(string id, object body) =>
        new(HttpMethod.Put, $"/api/v1/workflows/{id}/config") { Content = JsonContent.Create(body) };

    [Fact]
    public async Task Config_revisions_follow_the_etag_rules()
    {
        using HttpClient admin = api.PortalClient("admin");
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync("/api/v1/workflows/cfg-a")).StatusCode);

        string etag1 = await Helpers.CreateWorkflow(api, "cfg-a");
        Assert.Equal("\"cfg-a.1\"", etag1);

        // A second "first" revision: 412.
        using (HttpRequestMessage again = Put("cfg-a", new { config = Helpers.Workflow("cfg-a") }))
        {
            again.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
            Assert.Equal(HttpStatusCode.PreconditionFailed, (await admin.SendAsync(again)).StatusCode);
        }

        using (HttpRequestMessage put = Put("cfg-a", new { config = Helpers.Workflow("cfg-a", "second") }))
        {
            put.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag1));
            using HttpResponseMessage r = await admin.SendAsync(put);
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            Assert.Equal("\"cfg-a.2\"", r.Headers.ETag!.Tag);
        }

        // A stale ETag: 412, and nothing changes.
        using (HttpRequestMessage stale = Put("cfg-a", new { config = Helpers.Workflow("cfg-a") }))
        {
            stale.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag1));
            Assert.Equal(HttpStatusCode.PreconditionFailed, (await admin.SendAsync(stale)).StatusCode);
        }
        Assert.Equal(2, await api.WithDb(db => db.WorkflowRevisions.CountAsync(r => r.WorkflowId == "cfg-a")));
    }

    [Fact]
    public async Task A_config_with_the_wrong_shape_is_refused()
    {
        using HttpClient admin = api.PortalClient("admin");
        using HttpRequestMessage req = Put("shape-a", new { config = new JsonObject { ["id"] = "other", ["parse"] = 5 } });
        req.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
        using HttpResponseMessage r = await admin.SendAsync(req);
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        string body = await r.Content.ReadAsStringAsync();
        Assert.Contains("id must be the string", body, StringComparison.Ordinal);
        Assert.Contains("parse must be an object", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Concurrent_puts_on_one_etag_store_exactly_one_revision()
    {
        using HttpClient admin = api.PortalClient("admin");
        string etag = await Helpers.CreateWorkflow(api, "race-a");
        HttpStatusCode[] codes = await Task.WhenAll(Enumerable.Range(0, 6).Select(async i =>
        {
            using HttpRequestMessage put = Put("race-a", new { config = Helpers.Workflow("race-a", "v" + i) });
            put.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag));
            using HttpResponseMessage r = await admin.SendAsync(put);
            return r.StatusCode;
        }));
        Assert.Equal(1, codes.Count(c => c == HttpStatusCode.OK));
        Assert.Equal(5, codes.Count(c => c == HttpStatusCode.PreconditionFailed));
        Assert.Equal(2, await api.WithDb(db => db.WorkflowRevisions.CountAsync(r => r.WorkflowId == "race-a")));
    }
}
