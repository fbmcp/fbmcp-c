// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace Fbmcp.Api.IntegrationTests;

public class SavedFilterTests(ApiFactory api) : IClassFixture<ApiFactory>
{
    private HttpClient User(string name)
    {
        HttpClient c = api.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiFactory.PortalToken(["viewer"], name));
        return c;
    }

    private static HttpRequestMessage Put(object filters, string? ifMatch)
    {
        var put = new HttpRequestMessage(HttpMethod.Put, "/api/v1/saved-filters") { Content = JsonContent.Create(new { filters }) };
        if (ifMatch is not null) put.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        return put;
    }

    [Fact]
    public async Task A_user_saves_reads_and_replaces_their_filters_and_others_do_not_see_them()
    {
        using HttpClient c = User("filip");
        JsonObject empty = (await c.GetFromJsonAsync<JsonObject>("/api/v1/saved-filters"))!;
        Assert.Empty(empty["filters"]!.AsArray());
        string etag = empty["eTag"]!.GetValue<string>();

        var filter = new { name = "Grade 10", range = "90d", workflows = new[] { "school-grades" }, where = new[] { new { field = "school", values = new[] { "A" } } } };
        using HttpResponseMessage saved = await c.SendAsync(Put(new[] { filter }, etag));
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        string next = saved.Headers.ETag!.Tag;

        JsonObject read = (await c.GetFromJsonAsync<JsonObject>("/api/v1/saved-filters"))!;
        Assert.Equal("Grade 10", read["filters"]![0]!["name"]!.GetValue<string>());
        Assert.Equal("school", read["filters"]![0]!["where"]![0]!["field"]!.GetValue<string>());

        using HttpClient other = User("greta");
        Assert.Empty((await other.GetFromJsonAsync<JsonObject>("/api/v1/saved-filters"))!["filters"]!.AsArray());

        Assert.Equal(HttpStatusCode.PreconditionFailed, (await c.SendAsync(Put(Array.Empty<object>(), etag))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await c.SendAsync(Put(Array.Empty<object>(), next))).StatusCode);
    }

    [Fact]
    public async Task A_wrong_filter_is_refused_with_the_field()
    {
        using HttpClient c = User("hugo");
        using HttpResponseMessage bad = await c.SendAsync(Put(new[] { new { name = "" } }, null));
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Contains("filters[0].name", await bad.Content.ReadAsStringAsync());
    }
}
