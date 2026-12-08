// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.IntegrationTests;

public class AgentApiTests(ApiFactory api) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task Tokens_are_checked_on_every_agent_call()
    {
        using HttpClient none = api.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await none.GetAsync("/workflows/wf/config")).StatusCode);

        using HttpClient bad = api.CreateClient();
        bad.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "fbc_not-a-token");
        Assert.Equal(HttpStatusCode.Unauthorized, (await bad.GetAsync("/workflows/wf/config")).StatusCode);

        using HttpClient key = await api.AgentClient("auth-key", apiKeyHeader: true);
        await Helpers.Register(key, "auth-key", "s", "nothing-here");
        Assert.Equal(HttpStatusCode.NotFound, (await key.GetAsync("/workflows/nothing-here/config")).StatusCode);

        // A portal token is not an agent token, and the other way round.
        using HttpClient portal = api.PortalClient("admin");
        Assert.Equal(HttpStatusCode.Unauthorized, (await portal.GetAsync("/workflows/wf/config")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await key.GetAsync("/api/v1/workflows")).StatusCode);
    }

    [Fact]
    public async Task Revoked_tokens_and_disabled_agents_are_refused()
    {
        string token = await api.NewAgentToken("auth-revoke");
        using HttpClient c = api.CreateClient();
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
        using HttpClient op = api.PortalClient("operator");
        Assert.Equal(HttpStatusCode.NotFound, (await op.GetAsync("/api/v1/workflows/cfg-a")).StatusCode);

        string etag1 = await Helpers.CreateWorkflow(api, "cfg-a");
        Assert.Equal("\"cfg-a.1\"", etag1);

        // A second "first" revision: 412.
        using (HttpRequestMessage again = Put("cfg-a", new { config = Helpers.Workflow("cfg-a") }))
        {
            again.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
            Assert.Equal(HttpStatusCode.PreconditionFailed, (await op.SendAsync(again)).StatusCode);
        }

        using (HttpRequestMessage put = Put("cfg-a", new { config = Helpers.Workflow("cfg-a", "second") }))
        {
            put.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag1));
            using HttpResponseMessage r = await op.SendAsync(put);
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            Assert.Equal("\"cfg-a.2\"", r.Headers.ETag!.Tag);
        }

        // A stale ETag: 412, and nothing changes.
        using (HttpRequestMessage stale = Put("cfg-a", new { config = Helpers.Workflow("cfg-a") }))
        {
            stale.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag1));
            Assert.Equal(HttpStatusCode.PreconditionFailed, (await op.SendAsync(stale)).StatusCode);
        }
        Assert.Equal(2, await api.WithDb(db => db.WorkflowRevisions.CountAsync(r => r.WorkflowId == "cfg-a")));
    }

    [Fact]
    public async Task A_config_with_the_wrong_shape_is_refused()
    {
        using HttpClient op = api.PortalClient("operator");
        using HttpRequestMessage req = Put("shape-a", new { config = new JsonObject { ["id"] = "other", ["parse"] = 5 } });
        req.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
        using HttpResponseMessage r = await op.SendAsync(req);
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        string body = await r.Content.ReadAsStringAsync();
        Assert.Contains("id must be the string", body, StringComparison.Ordinal);
        Assert.Contains("parse must be an object", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Concurrent_puts_on_one_etag_store_exactly_one_revision()
    {
        using HttpClient op = api.PortalClient("operator");
        string etag = await Helpers.CreateWorkflow(api, "race-a");
        HttpStatusCode[] codes = await Task.WhenAll(Enumerable.Range(0, 6).Select(async i =>
        {
            using HttpRequestMessage put = Put("race-a", new { config = Helpers.Workflow("race-a", "v" + i) });
            put.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag));
            using HttpResponseMessage r = await op.SendAsync(put);
            return r.StatusCode;
        }));
        Assert.Equal(1, codes.Count(c => c == HttpStatusCode.OK));
        Assert.Equal(5, codes.Count(c => c == HttpStatusCode.PreconditionFailed));
        Assert.Equal(2, await api.WithDb(db => db.WorkflowRevisions.CountAsync(r => r.WorkflowId == "race-a")));
    }
}
