// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace Fbmcp.Api.IntegrationTests;

public class DashboardTests(ApiFactory api) : IClassFixture<ApiFactory>
{
    private static object Tile(string id, string range = "last_7d") =>
        new { id, width = 1, spec = new { kind = "total", title = "Errors", range, compare = "previousPeriod" } };

    private HttpClient User(string name)
    {
        HttpClient c = api.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiFactory.PortalToken(["viewer"], name));
        return c;
    }

    [Fact]
    public async Task A_user_creates_reads_updates_and_deletes_a_dashboard()
    {
        using HttpClient c = User("dana");
        using HttpResponseMessage created = await c.PostAsJsonAsync("/api/v1/dashboards", new { title = "October pace", tiles = new[] { Tile("t1") } });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        JsonObject d = (await created.Content.ReadFromJsonAsync<JsonObject>())!;
        string id = d["id"].S();
        string etag = created.Headers.ETag!.Tag;
        Assert.Equal(etag, d["eTag"].S());
        Assert.Equal("total", d["tiles"]![0]!["spec"]!["kind"].S());
        Assert.Equal("previousPeriod", d["tiles"]![0]!["spec"]!["compare"].S());

        using var put = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/dashboards/{id}")
        {
            Content = JsonContent.Create(new { title = "October pace", tiles = new[] { Tile("t1"), Tile("t2", "today") } }),
        };
        put.Headers.TryAddWithoutValidation("If-Match", etag);
        using HttpResponseMessage updated = await c.SendAsync(put);
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        Assert.NotEqual(etag, updated.Headers.ETag!.Tag);

        using var stale = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/dashboards/{id}")
        {
            Content = JsonContent.Create(new { title = "x", tiles = Array.Empty<object>() }),
        };
        stale.Headers.TryAddWithoutValidation("If-Match", etag);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await c.SendAsync(stale)).StatusCode);

        JsonArray list = (await c.GetFromJsonAsync<JsonArray>("/api/v1/dashboards"))!;
        Assert.Equal(2, list.Single(x => x!["id"].S() == id)!["tiles"]!.AsArray().Count);

        Assert.Equal(HttpStatusCode.NoContent, (await c.DeleteAsync($"/api/v1/dashboards/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync($"/api/v1/dashboards/{id}")).StatusCode);
    }

    [Fact]
    public async Task Filters_are_saved_with_the_dashboard_and_replaced_by_each_save()
    {
        using HttpClient c = User("fiona");
        using HttpResponseMessage created = await c.PostAsJsonAsync("/api/v1/dashboards", new
        {
            title = "Branch",
            tiles = new[] { Tile("t1") },
            filters = new { range = "last_24h", terminal = "T-013" },
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        JsonObject d = (await created.Content.ReadFromJsonAsync<JsonObject>())!;
        string id = d["id"].S();
        Assert.Equal("last_24h", d["filters"]!["range"].S());
        Assert.Equal("T-013", d["filters"]!["terminal"].S());

        JsonObject read = (await c.GetFromJsonAsync<JsonObject>($"/api/v1/dashboards/{id}"))!;
        Assert.Equal("T-013", read["filters"]!["terminal"].S());

        // A save without filters clears them: PUT replaces the whole dashboard.
        using var put = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/dashboards/{id}")
        {
            Content = JsonContent.Create(new { title = "Branch", tiles = new[] { Tile("t1") } }),
        };
        using HttpResponseMessage cleared = await c.SendAsync(put);
        Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);
        Assert.Null((await cleared.Content.ReadFromJsonAsync<JsonObject>())!["filters"]);
    }

    [Fact]
    public async Task A_tile_and_the_filters_can_name_several_workflows()
    {
        using HttpClient c = User("wanda");
        var tile = new { id = "t1", width = 6, spec = new { kind = "total", title = "Two", range = "last_7d", workflows = new[] { "atm", "net" } } };
        using HttpResponseMessage created = await c.PostAsJsonAsync("/api/v1/dashboards", new
        {
            title = "Pair",
            tiles = new[] { tile },
            filters = new { workflows = new[] { "atm", "net" } },
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        JsonObject d = (await c.GetFromJsonAsync<JsonObject>($"/api/v1/dashboards/{(await created.Content.ReadFromJsonAsync<JsonObject>())!["id"].S()}"))!;
        Assert.Equal(["atm", "net"], d["filters"]!["workflows"]!.AsArray().Select(w => w.S()));
        Assert.Equal(["atm", "net"], d["tiles"]![0]!["spec"]!["workflows"]!.AsArray().Select(w => w.S()));

        // tiles/check says the same.
        using HttpResponseMessage bad = await c.PostAsJsonAsync("/api/v1/tiles/check",
            new { kind = "categories", title = "c", range = "today", category = "fault", workflows = new[] { "atm", "net" } });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.NotNull((await bad.Content.ReadFromJsonAsync<JsonObject>())!["errors"]!["workflows"]);
    }

    [Fact]
    public async Task A_wrong_filter_is_a_validation_problem()
    {
        using HttpClient c = User("felix");
        using HttpResponseMessage r = await c.PostAsJsonAsync("/api/v1/dashboards", new
        {
            title = "Bad",
            tiles = Array.Empty<object>(),
            filters = new { range = "someday" },
        });
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.NotNull((await r.Content.ReadFromJsonAsync<JsonObject>())!["errors"]!["filters.range"]);
    }

    [Fact]
    public async Task A_folder_is_stored_trimmed_replaced_on_each_save_and_checked()
    {
        using HttpClient owner = User("fay");
        using HttpResponseMessage created = await owner.PostAsJsonAsync("/api/v1/dashboards",
            new { title = "Branch board", tiles = new[] { Tile("t1") }, folder = "  Branch   Nord " });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        JsonObject d = (await created.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal("Branch Nord", d["folder"].S());
        string id = d["id"].S();

        // A save replaces everything: without a folder the dashboard has none.
        using HttpResponseMessage cleared = await owner.PutAsJsonAsync($"/api/v1/dashboards/{id}", new { title = "Branch board", tiles = new[] { Tile("t1") } });
        Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);
        Assert.Null((await cleared.Content.ReadFromJsonAsync<JsonObject>())!["folder"]);

        using HttpResponseMessage tooLong = await owner.PutAsJsonAsync($"/api/v1/dashboards/{id}",
            new { title = "Branch board", tiles = new[] { Tile("t1") }, folder = new string('x', 41) });
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        Assert.NotNull((await tooLong.Content.ReadFromJsonAsync<JsonObject>())!["errors"]!["folder"]);
    }

    [Fact]
    public async Task A_shared_dashboard_is_read_only_for_others_and_names_its_owner()
    {
        using HttpClient owner = User("sam");
        using HttpClient other = User("ruth");
        using HttpResponseMessage created = await owner.PostAsJsonAsync("/api/v1/dashboards",
            new { title = "Branch board", tiles = new[] { Tile("t1") }, visibility = "everyone" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        JsonObject d = (await created.Content.ReadFromJsonAsync<JsonObject>())!;
        string id = d["id"].S();
        Assert.Equal("everyone", d["visibility"].S());
        Assert.True(d["mine"]!.GetValue<bool>());

        JsonObject seen = (await other.GetFromJsonAsync<JsonArray>("/api/v1/dashboards"))!.Single(x => x!["id"].S() == id)!.AsObject();
        Assert.False(seen["mine"]!.GetValue<bool>());
        Assert.Equal("sam", seen["ownerName"].S());
        Assert.Equal(HttpStatusCode.OK, (await other.GetAsync($"/api/v1/dashboards/{id}")).StatusCode);

        using var put = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/dashboards/{id}")
        {
            Content = JsonContent.Create(new { title = "Mine now", tiles = Array.Empty<object>() }),
        };
        Assert.Equal(HttpStatusCode.Forbidden, (await other.SendAsync(put)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await other.DeleteAsync($"/api/v1/dashboards/{id}")).StatusCode);

        // The owner stops sharing it: a save without visibility makes it private again.
        using var unshare = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/dashboards/{id}")
        {
            Content = JsonContent.Create(new { title = "Branch board", tiles = new[] { Tile("t1") } }),
        };
        using HttpResponseMessage unshared = await owner.SendAsync(unshare);
        Assert.Equal("private", (await unshared.Content.ReadFromJsonAsync<JsonObject>())!["visibility"].S());
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/v1/dashboards/{id}")).StatusCode);
        Assert.DoesNotContain((await other.GetFromJsonAsync<JsonArray>("/api/v1/dashboards"))!, x => x!["id"].S() == id);
    }

    [Fact]
    public async Task Other_users_never_see_a_dashboard()
    {
        using HttpClient owner = User("olga");
        using HttpClient other = User("otto");
        using HttpResponseMessage created = await owner.PostAsJsonAsync("/api/v1/dashboards", new { title = "Mine", tiles = new[] { Tile("t1") } });
        string id = (await created.Content.ReadFromJsonAsync<JsonObject>())!["id"].S();

        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/v1/dashboards/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.DeleteAsync($"/api/v1/dashboards/{id}")).StatusCode);
        Assert.DoesNotContain((await other.GetFromJsonAsync<JsonArray>("/api/v1/dashboards"))!, x => x!["id"].S() == id);
    }

    [Fact]
    public async Task A_wrong_tile_is_a_validation_problem_with_its_path()
    {
        using HttpClient c = User("vera");
        using HttpResponseMessage r = await c.PostAsJsonAsync("/api/v1/dashboards", new { title = "Bad", tiles = new[] { Tile("t1", "someday") } });
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        JsonObject problem = (await r.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.NotNull(problem["errors"]!["tiles[0].spec.range"]);
    }

    [Fact]
    public async Task Check_returns_the_spec_with_defaults_or_the_wrong_fields()
    {
        using HttpClient c = User("carl");
        using HttpResponseMessage ok = await c.PostAsJsonAsync("/api/v1/tiles/check", new { kind = "terminals", title = "Top", range = "last_30d" });
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal(10, (await ok.Content.ReadFromJsonAsync<JsonObject>())!["limit"]!.GetValue<int>());

        using HttpResponseMessage bad = await c.PostAsJsonAsync("/api/v1/tiles/check", new { kind = "donut", title = "Top", range = "last_30d" });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.NotNull((await bad.Content.ReadFromJsonAsync<JsonObject>())!["errors"]!["kind"]);
    }

    [Fact]
    public async Task Dashboards_need_a_signed_in_user()
    {
        using HttpClient anonymous = api.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/v1/dashboards")).StatusCode);
    }

    [Fact]
    public async Task Tiles_take_a_width_of_12_columns_and_an_optional_height()
    {
        using HttpClient c = User("hana");
        var half = new { id = "t1", width = 6, height = 10, spec = new { kind = "total", title = "Errors", range = "last_7d" } };
        var full = new { id = "t2", width = 12, spec = new { kind = "total", title = "Errors", range = "last_7d" } };
        using HttpResponseMessage created = await c.PostAsJsonAsync("/api/v1/dashboards", new { title = "Split", tiles = new object[] { half, full } });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        JsonArray tiles = (await created.Content.ReadFromJsonAsync<JsonObject>())!["tiles"]!.AsArray();
        Assert.Equal(6, tiles[0]!["width"]!.GetValue<int>());
        Assert.Equal(10, tiles[0]!["height"]!.GetValue<int>());
        Assert.Null(tiles[1]!["height"]);

        var wrong = new { id = "t1", width = 13, height = 2, spec = new { kind = "total", title = "Errors", range = "last_7d" } };
        using HttpResponseMessage r = await c.PostAsJsonAsync("/api/v1/dashboards", new { title = "Bad", tiles = new[] { wrong } });
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        JsonObject errors = (await r.Content.ReadFromJsonAsync<JsonObject>())!["errors"]!.AsObject();
        Assert.NotNull(errors["tiles[0].width"]);
        Assert.NotNull(errors["tiles[0].height"]);
    }

    private static async Task SignIn(HttpClient c) => Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/api/v1/me")).StatusCode);

    private static HttpRequestMessage Put(string url, object body, string? ifMatch = null)
    {
        var r = new HttpRequestMessage(HttpMethod.Put, url) { Content = JsonContent.Create(body) };
        if (ifMatch is not null) r.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        return r;
    }

    [Fact]
    public async Task A_dashboard_is_shared_with_named_users_to_view_or_edit()
    {
        using HttpClient owner = User("nora");
        using HttpClient viewer = User("vic");
        using HttpClient editor = User("edda");
        using HttpClient outsider = User("otto");
        foreach (HttpClient c in new[] { owner, viewer, editor, outsider }) await SignIn(c);

        // The share dialog finds users who have signed in, by name, and never lists the searcher.
        JsonArray found = (await owner.GetFromJsonAsync<JsonArray>("/api/v1/users?q=ED"))!;
        Assert.Equal(["user-edda"], found.Select(u => u!["userId"].S()));
        Assert.DoesNotContain((await owner.GetFromJsonAsync<JsonArray>("/api/v1/users"))!, u => u!["userId"].S() == "user-nora");

        using HttpResponseMessage created = await owner.PostAsJsonAsync("/api/v1/dashboards", new { title = "Ops board", tiles = new[] { Tile("t1") } });
        string id = (await created.Content.ReadFromJsonAsync<JsonObject>())!["id"].S();
        string shares = $"/api/v1/dashboards/{id}/shares";

        // Private: nobody else sees it.
        Assert.Equal(HttpStatusCode.NotFound, (await viewer.GetAsync($"/api/v1/dashboards/{id}")).StatusCode);

        using HttpResponseMessage set = await owner.SendAsync(Put(shares, new
        {
            shares = new[] { new { userId = "user-vic", access = "view" }, new { userId = "user-edda", access = "edit" } },
        }));
        Assert.Equal(HttpStatusCode.OK, set.StatusCode);
        Assert.Equal(["edda:edit", "vic:view"], (await set.Content.ReadFromJsonAsync<JsonArray>())!.Select(x => $"{x!["name"].S()}:{x["access"].S()}"));

        JsonObject mine = (await owner.GetFromJsonAsync<JsonArray>("/api/v1/dashboards"))!.Single(x => x!["id"].S() == id)!.AsObject();
        Assert.Equal("owner", mine["access"].S());
        Assert.Equal(2, mine["sharedWith"]!.GetValue<int>());

        // The viewer reads it and changes nothing.
        JsonObject seenByViewer = (await viewer.GetFromJsonAsync<JsonArray>("/api/v1/dashboards"))!.Single(x => x!["id"].S() == id)!.AsObject();
        Assert.Equal("view", seenByViewer["access"].S());
        Assert.Equal("nora", seenByViewer["ownerName"].S());
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.SendAsync(Put($"/api/v1/dashboards/{id}", new { title = "x", tiles = Array.Empty<object>() }))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.DeleteAsync($"/api/v1/dashboards/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync(shares)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await outsider.GetAsync($"/api/v1/dashboards/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await outsider.GetAsync(shares)).StatusCode);

        // The editor changes the title and tiles. The visibility and the owner's name are not theirs to change.
        using HttpResponseMessage edited = await editor.SendAsync(Put($"/api/v1/dashboards/{id}",
            new { title = "Ops board v2", tiles = new[] { Tile("t1"), Tile("t2") }, visibility = "everyone" }));
        Assert.Equal(HttpStatusCode.OK, edited.StatusCode);
        JsonObject after = (await edited.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal("Ops board v2", after["title"].S());
        Assert.Equal(2, after["tiles"]!.AsArray().Count);
        Assert.Equal("private", after["visibility"].S());
        Assert.Equal("nora", after["ownerName"].S());
        Assert.Equal("edit", after["access"].S());
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await editor.SendAsync(Put($"/api/v1/dashboards/{id}",
            new { title = "late", tiles = Array.Empty<object>() }, ifMatch: "\"d1\""))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await editor.DeleteAsync($"/api/v1/dashboards/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await editor.SendAsync(Put(shares, new { shares = Array.Empty<object>() }))).StatusCode);

        // Sharing needs users who signed in, no owner, no duplicates and a known access.
        foreach (object[] bad in new[]
        {
            new object[] { new { userId = "user-ghost", access = "view" } },
            new object[] { new { userId = "user-nora", access = "view" } },
            new object[] { new { userId = "user-vic", access = "view" }, new { userId = "user-vic", access = "edit" } },
            new object[] { new { userId = "user-vic", access = "admin" } },
        })
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await owner.SendAsync(Put(shares, new { shares = bad }))).StatusCode);
        }

        // Stop sharing: the viewer loses it, and deleting removes the shares with it.
        using HttpResponseMessage cleared = await owner.SendAsync(Put(shares, new { shares = new[] { new { userId = "user-edda", access = "edit" } } }));
        Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await viewer.GetAsync($"/api/v1/dashboards/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await owner.DeleteAsync($"/api/v1/dashboards/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await editor.GetAsync($"/api/v1/dashboards/{id}")).StatusCode);
    }
}
