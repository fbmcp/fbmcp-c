// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Nodes;

namespace Fbmcp.Api.IntegrationTests;

public class OpenApiTests(ApiFactory api) : IClassFixture<ApiFactory>
{
    public static TheoryData<string> Documents => new() { "agent", "ingest", "operator" };

    /// <summary>
    /// docs/api/{name}.openapi.json must match what the code serves. FBMCPC_UPDATE_OPENAPI=1 rewrites them
    /// (after an intended API change); the portal's client is generated from operator.openapi.json.
    /// </summary>
    [Theory]
    [MemberData(nameof(Documents))]
    public async Task Committed_documents_are_current(string name)
    {
        using HttpClient c = api.PortalClient("viewer");
        string served = Normalize(await c.GetStringAsync($"/openapi/{name}.json"));
        string file = $"{name}.openapi.json";
        if (Environment.GetEnvironmentVariable("FBMCPC_UPDATE_OPENAPI") == "1")
        {
            File.WriteAllText(Path.Combine(RepoRoot(), "docs", "api", file), served);
            return;
        }
        string committed = Path.Combine(AppContext.BaseDirectory, "docs", "api", file);
        Assert.True(File.Exists(committed), $"docs/api/{file} is missing; run the tests with FBMCPC_UPDATE_OPENAPI=1");
        Assert.True(Normalize(File.ReadAllText(committed)) == served, $"docs/api/{file} is stale; run the tests with FBMCPC_UPDATE_OPENAPI=1");
    }

    [Theory]
    [MemberData(nameof(Documents))]
    public async Task Documents_need_a_signed_in_user(string name)
    {
        using HttpClient c = api.CreateClient();
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await c.GetAsync($"/openapi/{name}.json")).StatusCode);
    }

    [Fact]
    public async Task Every_operator_call_has_an_operation_id_and_a_tag()
    {
        using HttpClient c = api.PortalClient("viewer");
        JsonObject doc = (JsonObject)JsonNode.Parse(await c.GetStringAsync("/openapi/operator.json"))!;
        var ops = doc["paths"]!.AsObject().SelectMany(p => p.Value!.AsObject().Where(m => m.Key != "parameters").Select(m => (Path: p.Key, Op: m.Value!.AsObject()))).ToList();
        Assert.NotEmpty(ops);
        Assert.All(ops, o => Assert.False(string.IsNullOrEmpty(o.Op["operationId"]?.GetValue<string>()), o.Path));
        Assert.All(ops, o => Assert.NotNull(o.Op["tags"]));
        Assert.Equal(ops.Count, ops.Select(o => o.Op["operationId"]!.GetValue<string>()).Distinct().Count());
        Assert.All(ops, o => Assert.StartsWith("/api/v1/", o.Path, StringComparison.Ordinal));
    }

    private static string Normalize(string json) =>
        JsonNode.Parse(json)!.ToJsonString(new JsonSerializerOptions { WriteIndented = true }).ReplaceLineEndings("\n") + "\n";

    private static string RepoRoot()
    {
        DirectoryInfo? d = new(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "fbmcp-c.slnx")))
        {
            d = d.Parent;
        }
        return d!.FullName;
    }
}
