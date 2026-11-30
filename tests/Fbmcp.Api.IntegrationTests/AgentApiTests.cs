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
    public async Task Config_revisions_follow_the_etag_rules()
    {
        using HttpClient a = await api.AgentClient("config-agent");
        Assert.Equal(HttpStatusCode.NotFound, (await a.GetAsync("/workflows/cfg-a/config")).StatusCode);

        // No condition at all: 412.
        Assert.Equal(HttpStatusCode.PreconditionFailed,
            (await a.PutAsJsonAsync("/workflows/cfg-a/config", new { config = Helpers.Workflow("cfg-a") })).StatusCode);

        string etag1 = await Helpers.CreateWorkflow(a, "cfg-a");
        Assert.Equal("\"cfg-a.1\"", etag1);

        // A second "first" revision: 412.
        using (var again = new HttpRequestMessage(HttpMethod.Put, "/workflows/cfg-a/config") { Content = JsonContent.Create(new { config = Helpers.Workflow("cfg-a") }) })
        {
            again.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
            Assert.Equal(HttpStatusCode.PreconditionFailed, (await a.SendAsync(again)).StatusCode);
        }

        JsonObject changed = Helpers.Workflow("cfg-a", "second");
        changed["revision"] = 99;
        using (var put = new HttpRequestMessage(HttpMethod.Put, "/workflows/cfg-a/config")
               { Content = JsonContent.Create(new { config = changed, hash = "abc", agentId = "config-agent", actor = "sync" }) })
        {
            put.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag1));
            using HttpResponseMessage r = await a.SendAsync(put);
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            Assert.Equal("\"cfg-a.2\"", r.Headers.ETag!.Tag);
            JsonObject doc = (await r.Content.ReadFromJsonAsync<JsonObject>())!;
            Assert.Equal(2, doc["revision"]!.GetValue<long>());
            Assert.False(doc["config"]!.AsObject().ContainsKey("revision"));
            Assert.Equal("agent:config-agent/sync", doc["updatedBy"].S());
            Assert.Equal("config-agent", (await api.WithDb(db => db.WorkflowRevisions.FirstAsync(x => x.WorkflowId == "cfg-a" && x.Revision == 2))).AgentId);
        }

        // A stale ETag: 412, and nothing changes.
        using (var stale = new HttpRequestMessage(HttpMethod.Put, "/workflows/cfg-a/config") { Content = JsonContent.Create(new { config = Helpers.Workflow("cfg-a") }) })
        {
            stale.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag1));
            Assert.Equal(HttpStatusCode.PreconditionFailed, (await a.SendAsync(stale)).StatusCode);
        }

        using HttpResponseMessage latest = await a.GetAsync("/workflows/cfg-a/config");
        Assert.Equal("\"cfg-a.2\"", latest.Headers.ETag!.Tag);
        JsonObject rev1 = (await a.GetFromJsonAsync<JsonObject>("/workflows/cfg-a/config/1"))!;
        Assert.Null(rev1["config"]!["description"]);
        Assert.Equal(HttpStatusCode.NotFound, (await a.GetAsync("/workflows/cfg-a/config/3")).StatusCode);
    }

    [Fact]
    public async Task A_config_with_the_wrong_shape_is_refused()
    {
        using HttpClient a = await api.AgentClient("shape-agent");
        using var req = new HttpRequestMessage(HttpMethod.Put, "/workflows/shape-a/config")
            { Content = JsonContent.Create(new { config = new JsonObject { ["id"] = "other", ["parse"] = 5 } }) };
        req.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
        using HttpResponseMessage r = await a.SendAsync(req);
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        string body = await r.Content.ReadAsStringAsync();
        Assert.Contains("id must be the string", body, StringComparison.Ordinal);
        Assert.Contains("parse must be an object", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Concurrent_puts_on_one_etag_store_exactly_one_revision()
    {
        using HttpClient a = await api.AgentClient("race-agent");
        string etag = await Helpers.CreateWorkflow(a, "race-a");
        HttpStatusCode[] codes = await Task.WhenAll(Enumerable.Range(0, 6).Select(async i =>
        {
            using var put = new HttpRequestMessage(HttpMethod.Put, "/workflows/race-a/config")
                { Content = JsonContent.Create(new { config = Helpers.Workflow("race-a", "v" + i) }) };
            put.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag));
            using HttpResponseMessage r = await a.SendAsync(put);
            return r.StatusCode;
        }));
        Assert.Equal(1, codes.Count(c => c == HttpStatusCode.OK));
        Assert.Equal(5, codes.Count(c => c == HttpStatusCode.PreconditionFailed));
        Assert.Equal(2, await api.WithDb(db => db.WorkflowRevisions.CountAsync(r => r.WorkflowId == "race-a")));
    }
}

public class ActorTests(ApiFactory api) : IClassFixture<ApiFactory>
{
    /// <summary>Regression: fbmcp-w's actor is already "agent:&lt;id&gt;"; it was stored as "agent:x/agent:x".</summary>
    [Fact]
    public async Task An_actor_that_names_the_agent_is_not_prefixed_again()
    {
        using HttpClient a = await api.AgentClient("actor-a");
        using var put = new HttpRequestMessage(HttpMethod.Put, "/workflows/actor-wf/config")
            { Content = JsonContent.Create(new { config = Helpers.Workflow("actor-wf"), actor = "agent:actor-a" }) };
        put.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
        using HttpResponseMessage r = await a.SendAsync(put);
        Assert.Equal("agent:actor-a", (await r.Content.ReadFromJsonAsync<JsonObject>())!["updatedBy"].S());
    }
}
