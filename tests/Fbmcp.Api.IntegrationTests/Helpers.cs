// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace Fbmcp.Api.IntegrationTests;

internal static class Helpers
{
    public static JsonObject Workflow(string id, string? description = null) => new()
    {
        ["schemaVersion"] = 1,
        ["id"] = id,
        ["description"] = description,
        ["parse"] = new JsonObject { ["parser"] = "pattern" },
        ["report"] = new JsonObject { ["reporters"] = new JsonArray() },
    };

    /// <summary>Stores the first revision of a workflow as an agent would (If-None-Match: *).</summary>
    public static async Task<string> CreateWorkflow(HttpClient agent, string id)
    {
        using var req = new HttpRequestMessage(HttpMethod.Put, $"/workflows/{id}/config") { Content = JsonContent.Create(new { config = Workflow(id) }) };
        req.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
        using HttpResponseMessage r = await agent.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return r.Headers.ETag!.Tag;
    }

    public static async Task Register(HttpClient agent, string agentId, string session, params string[] workflows)
    {
        using HttpResponseMessage r = await agent.PostAsJsonAsync($"/agents/{agentId}/register",
            new { agentId, sessionId = session, host = "test-host", workflows, maxConcurrentRuns = 1 });
        Assert.Equal(HttpStatusCode.NoContent, r.StatusCode);
    }

    public static async Task<JsonObject> CreateWork(HttpClient portal, string workflowId, string? target = null, string? requestId = null)
    {
        using HttpResponseMessage r = await portal.PostAsJsonAsync("/api/v1/work",
            new { workflowId, archives = new[] { "/data/in/a.zip" }, sets = new[] { "parse.parser=jsonl" }, targetAgentId = target, requestId });
        Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
        return (await r.Content.ReadFromJsonAsync<JsonObject>())!;
    }

    public static async Task<JsonObject?> Poll(HttpClient agent, string agentId, int wait = 0)
    {
        using HttpResponseMessage r = await agent.GetAsync($"/agents/{agentId}/work?wait={wait}");
        Assert.True(r.StatusCode is HttpStatusCode.OK or HttpStatusCode.NoContent, await r.Content.ReadAsStringAsync());
        return r.StatusCode == HttpStatusCode.NoContent ? null : await r.Content.ReadFromJsonAsync<JsonObject>();
    }

    public static async Task<(HttpStatusCode Status, JsonObject? Lease)> Claim(HttpClient agent, string agentId, string workId)
    {
        using HttpResponseMessage r = await agent.PostAsJsonAsync($"/work/{workId}/claim", new { agentId });
        return (r.StatusCode, r.IsSuccessStatusCode ? await r.Content.ReadFromJsonAsync<JsonObject>() : null);
    }

    public static string S(this JsonNode? n) => n!.GetValue<string>();
}
