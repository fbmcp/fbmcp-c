// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fbmcp.Api.IntegrationTests;
using YamlDotNet.Serialization;

namespace Fbmcp.Api.ContractTests;

/// <summary>
/// The agent API that fbmcp-c serves against docs/api/agent-contract.yaml, fbmcp-w's contract (copied,
/// not shared). Same paths, methods and operation ids; every response code the contract names; every
/// field it names, both ways. Extra codes (400, 403, 404) and extra optional fields are allowed.
/// </summary>
public class ContractTests(ApiFactory api) : IClassFixture<ApiFactory>
{
    private static readonly string[] Methods = ["get", "put", "post", "delete", "patch"];

    private static JsonObject Contract()
    {
        object? yaml = new DeserializerBuilder().Build().Deserialize<object>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "docs", "api", "agent-contract.yaml")));
        return (JsonObject)JsonSerializer.SerializeToNode(yaml)!;
    }

    private async Task<JsonObject> Served()
    {
        using HttpClient c = api.CreateClient();
        return (JsonObject)JsonNode.Parse(await c.GetStringAsync("/openapi/agent.json"))!;
    }

    private static IEnumerable<(string Path, string Method, JsonObject Op)> Operations(JsonObject doc) =>
        doc["paths"]!.AsObject().SelectMany(p => p.Value!.AsObject()
            .Where(m => Methods.Contains(m.Key))
            .Select(m => (p.Key, m.Key, m.Value!.AsObject())));

    /// <summary>Follows $ref, allOf/anyOf/oneOf with null, to the object schema.</summary>
    private static JsonObject? Resolve(JsonObject doc, JsonNode? schema)
    {
        for (int i = 0; i < 10 && schema is JsonObject s; i++)
        {
            if (s["$ref"]?.GetValue<string>() is { } r)
            {
                schema = r.TrimStart('#', '/').Split('/').Aggregate((JsonNode?)doc, (n, part) => n?[part]);
                continue;
            }
            JsonArray? union = (s["anyOf"] ?? s["oneOf"] ?? s["allOf"]) as JsonArray;
            if (union is not null)
            {
                schema = union.FirstOrDefault(x => x is JsonObject o && o["type"]?.ToString() != "null");
                continue;
            }
            return s;
        }
        return null;
    }

    private static HashSet<string> Properties(JsonObject? schema) =>
        (schema?["properties"] as JsonObject)?.Select(p => p.Key).ToHashSet() ?? [];

    private static HashSet<string> Required(JsonObject? schema) =>
        (schema?["required"] as JsonArray)?.Select(x => x!.GetValue<string>()).ToHashSet() ?? [];

    private static JsonObject? Body(JsonObject doc, JsonObject? holder) =>
        Resolve(doc, holder?["content"]?["application/json"]?["schema"]);

    [Fact]
    public async Task Paths_methods_and_operation_ids_match()
    {
        JsonObject contract = Contract(), served = await Served();
        var want = Operations(contract).Select(o => (o.Path, o.Method, Id: o.Op["operationId"]?.ToString())).OrderBy(x => x.Path).ThenBy(x => x.Method).ToList();
        var have = Operations(served).Select(o => (o.Path, o.Method, Id: o.Op["operationId"]?.ToString())).OrderBy(x => x.Path).ThenBy(x => x.Method).ToList();
        Assert.Equal(want, have);
    }

    [Fact]
    public async Task Every_response_code_of_the_contract_is_served()
    {
        JsonObject contract = Contract(), served = await Served();
        foreach ((string path, string method, JsonObject op) in Operations(contract))
        {
            JsonObject ours = served["paths"]![path]![method]!.AsObject();
            foreach (string code in op["responses"]!.AsObject().Select(r => r.Key))
            {
                Assert.True(ours["responses"]?[code] is not null, $"{method.ToUpperInvariant()} {path} does not declare {code}");
            }
        }
    }

    [Fact]
    public async Task Request_bodies_accept_every_field_and_require_no_more()
    {
        JsonObject contract = Contract(), served = await Served();
        foreach ((string path, string method, JsonObject op) in Operations(contract).Where(o => o.Op["requestBody"] is not null))
        {
            JsonObject? theirs = Body(contract, op["requestBody"]!.AsObject());
            JsonObject? ours = Body(served, served["paths"]![path]![method]!["requestBody"]?.AsObject());
            Assert.True(ours is not null, $"{method} {path}: no request body");
            Assert.Subset(Properties(ours), Properties(theirs));
            Assert.Superset(Required(ours), Required(theirs));
        }
    }

    [Fact]
    public async Task Response_bodies_carry_every_field_of_the_contract()
    {
        JsonObject contract = Contract(), served = await Served();
        foreach ((string path, string method, JsonObject op) in Operations(contract))
        {
            foreach ((string code, JsonNode? response) in op["responses"]!.AsObject())
            {
                if (Body(contract, response?.AsObject()) is not { } theirs)
                {
                    continue;
                }
                JsonObject? ours = Body(served, served["paths"]![path]![method]!["responses"]![code]!.AsObject());
                Assert.True(ours is not null, $"{method} {path} {code}: no body");
                Assert.Subset(Properties(ours), Properties(theirs));
                Assert.Subset(Properties(ours), Required(theirs));
            }
        }
    }

    /// <summary>Facts of fbmcp-w's client that the YAML does not say (docs/features/agent-api.md), checked the way the client works.</summary>
    [Fact]
    public async Task The_client_can_round_trip_the_etag()
    {
        using HttpClient a = await api.AgentClient("ct-etag");
        using (var create = new HttpRequestMessage(HttpMethod.Put, "/workflows/ct-wf/config") { Content = JsonContent.Create(new { config = new { id = "ct-wf" } }) })
        {
            create.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
            Assert.Equal(HttpStatusCode.OK, (await a.SendAsync(create)).StatusCode);
        }
        using HttpResponseMessage get = await a.GetAsync("/workflows/ct-wf/config");
        string? tag = get.Headers.ETag?.Tag; // HttpRemoteApi reads r.Headers.ETag?.Tag ...
        Assert.NotNull(tag);
        Assert.False(get.Headers.ETag!.IsWeak);
        using var put = new HttpRequestMessage(HttpMethod.Put, "/workflows/ct-wf/config") { Content = JsonContent.Create(new { config = new { id = "ct-wf", description = "x" } }) };
        put.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(tag!)); // ... and sends it back parsed.
        Assert.Equal(HttpStatusCode.OK, (await a.SendAsync(put)).StatusCode);
    }

    [Fact]
    public async Task Empty_polls_answer_204_without_a_body()
    {
        using HttpClient a = await api.AgentClient("ct-poll");
        await a.PostAsJsonAsync("/agents/ct-poll/register", new { agentId = "ct-poll", sessionId = "s", workflows = Array.Empty<string>() });
        using HttpResponseMessage r = await a.GetAsync("/agents/ct-poll/work?wait=0");
        Assert.Equal(HttpStatusCode.NoContent, r.StatusCode);
        Assert.Empty(await r.Content.ReadAsByteArrayAsync());
    }
}
