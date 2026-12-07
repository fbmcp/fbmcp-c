// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace Fbmcp.Api.IntegrationTests;

public class WorkflowGroupTests(ApiFactory api) : IClassFixture<ApiFactory>
{
    private HttpClient User(string name)
    {
        HttpClient c = api.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiFactory.PortalToken(["viewer"], name));
        return c;
    }

    private static HttpRequestMessage Put(object groups, string? ifMatch)
    {
        var put = new HttpRequestMessage(HttpMethod.Put, "/api/v1/workflow-groups") { Content = JsonContent.Create(new { groups }) };
        if (ifMatch is not null)
        {
            put.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }
        return put;
    }

    [Fact]
    public async Task A_user_saves_reads_and_replaces_their_groups()
    {
        using HttpClient c = User("gina");
        JsonObject empty = (await c.GetFromJsonAsync<JsonObject>("/api/v1/workflow-groups"))!;
        Assert.Empty(empty["groups"]!.AsArray());
        string etag = empty["eTag"].S();

        using HttpResponseMessage saved = await c.SendAsync(Put(new[] { new { name = "Hardware errors", workflows = new[] { "xfs-dispense", "xfs-deposit" } } }, etag));
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        string next = saved.Headers.ETag!.Tag;
        Assert.NotEqual(etag, next);

        JsonObject read = (await c.GetFromJsonAsync<JsonObject>("/api/v1/workflow-groups"))!;
        Assert.Equal("Hardware errors", read["groups"]![0]!["name"].S());
        Assert.Equal(2, read["groups"]![0]!["workflows"]!.AsArray().Count);

        // The ETag read before the save is stale now.
        using HttpResponseMessage stale = await c.SendAsync(Put(Array.Empty<object>(), etag));
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);

        using HttpResponseMessage cleared = await c.SendAsync(Put(Array.Empty<object>(), next));
        Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);
        Assert.Empty((await c.GetFromJsonAsync<JsonObject>("/api/v1/workflow-groups"))!["groups"]!.AsArray());
    }

    [Fact]
    public async Task Groups_are_each_users_own()
    {
        using HttpClient hana = User("hana");
        using HttpClient ivan = User("ivan");
        using HttpResponseMessage saved = await hana.SendAsync(Put(new[] { new { name = "Mine", workflows = new[] { "a", "b" } } }, null));
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Empty((await ivan.GetFromJsonAsync<JsonObject>("/api/v1/workflow-groups"))!["groups"]!.AsArray());
    }

    [Fact]
    public async Task A_wrong_group_names_the_field()
    {
        using HttpClient c = User("jon");
        using HttpResponseMessage bad = await c.SendAsync(Put(new[] { new { name = "One", workflows = new[] { "a" } } }, null));
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        JsonObject problem = (await bad.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.NotNull(problem["errors"]!["groups[0].workflows"]);
    }
}
