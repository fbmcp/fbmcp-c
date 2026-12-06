// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace Fbmcp.Api.IntegrationTests;

public class UsageTests(ApiFactory api) : IClassFixture<ApiFactory>
{
    private HttpClient User(string name, params string[] roles)
    {
        HttpClient c = api.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiFactory.PortalToken(roles, name));
        return c;
    }

    private static object View(string page, string? section, int seconds) =>
        new { time = DateTimeOffset.UtcNow.AddSeconds(-5), kind = "view", page, section, seconds };

    private static object Action(string name, string? target = null) =>
        new { time = DateTimeOffset.UtcNow.AddSeconds(-3), kind = "action", page = "explore", name, target };

    [Fact]
    public async Task Admins_see_time_per_user_page_and_action()
    {
        string tag = Guid.NewGuid().ToString("N")[..8];
        using HttpClient ana = User("ana" + tag, "viewer");
        using HttpClient ben = User("ben" + tag, "viewer");
        Assert.Equal(HttpStatusCode.NoContent, (await ana.PostAsJsonAsync("/api/v1/usage", new
        {
            sessionId = "s-ana-" + tag,
            events = new object[] { View("explore", "flows", 120), View("explore", "events", 30), View("runs", null, 45), Action("filter.changed", "wf-" + tag) },
        })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await ben.PostAsJsonAsync("/api/v1/usage", new
        {
            sessionId = "s-ben-" + tag,
            events = new object[] { View("explore", "flows", 60), Action("filter.changed", "wf-" + tag) },
        })).StatusCode);

        using HttpClient admin = User("root" + tag, "viewer", "admin");
        JsonObject all = (await admin.GetFromJsonAsync<JsonObject>("/api/v1/usage"))!;
        JsonObject anaRow = all["users"]!.AsArray().Select(x => x!.AsObject()).Single(u => u["userName"].S() == "ana" + tag);
        Assert.Equal(195, anaRow["seconds"]!.GetValue<long>());
        Assert.Equal(1, anaRow["sessions"]!.GetValue<int>());
        Assert.Equal(1, anaRow["actions"]!.GetValue<int>());
        Assert.Equal("explore", anaRow["topPage"].S());
        JsonObject flows = all["pages"]!.AsArray().Select(x => x!.AsObject()).Single(p => p["page"].S() == "explore" && p["section"].S() == "flows");
        Assert.True(flows["seconds"]!.GetValue<long>() >= 180);
        Assert.True(flows["users"]!.GetValue<int>() >= 2);
        JsonObject filter = all["actions"]!.AsArray().Select(x => x!.AsObject()).Single(a => a["target"].S() == "wf-" + tag);
        Assert.Equal(2, filter["count"]!.GetValue<int>());
        Assert.Equal(2, filter["users"]!.GetValue<int>());
        Assert.NotEmpty(all["days"]!.AsArray());

        JsonObject one = (await admin.GetFromJsonAsync<JsonObject>("/api/v1/usage?userId=" + anaRow["userId"].S()))!;
        Assert.Single(one["users"]!.AsArray());
        Assert.Equal(195, one["totalSeconds"]!.GetValue<long>());
        JsonObject session = one["recentSessions"]![0]!.AsObject();
        Assert.Equal("s-ana-" + tag, session["sessionId"].S());
        Assert.Equal(2, session["pages"]!.GetValue<int>());
    }

    [Fact]
    public async Task Only_admins_read_usage_and_any_user_may_report_it()
    {
        using HttpClient viewer = User("vera", "viewer");
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/v1/usage")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await viewer.PostAsJsonAsync("/api/v1/usage", new { sessionId = "s1", events = new[] { View("overview", null, 10) } })).StatusCode);
        using HttpClient anonymous = api.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync("/api/v1/usage", new { sessionId = "s1", events = new[] { View("overview", null, 10) } })).StatusCode);
    }

    [Theory]
    [InlineData("view", "Explore", null, 10)]
    [InlineData("view", "explore", null, 0)]
    [InlineData("view", "explore", null, 99999)]
    [InlineData("hover", "explore", null, 10)]
    [InlineData("action", "explore", null, null)]
    [InlineData("action", "explore", "Has Spaces", null)]
    public async Task Bad_events_are_refused_and_nothing_is_stored(string kind, string page, string? name, int? seconds)
    {
        using HttpClient c = User("val", "viewer");
        using HttpResponseMessage r = await c.PostAsJsonAsync("/api/v1/usage", new
        {
            sessionId = "s-bad",
            events = new[] { new { time = DateTimeOffset.UtcNow, kind, page, section = (string?)null, name, target = (string?)null, seconds } },
        });
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
    }

    [Fact]
    public async Task Old_events_oversized_batches_and_bad_sessions_are_refused()
    {
        using HttpClient c = User("val2", "viewer");
        var old = new { time = DateTimeOffset.UtcNow.AddDays(-30), kind = "view", page = "runs", section = (string?)null, seconds = 5 };
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync("/api/v1/usage", new { sessionId = "s", events = new[] { old } })).StatusCode);
        object[] many = Enumerable.Range(0, 101).Select(_ => View("runs", null, 1)).ToArray();
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync("/api/v1/usage", new { sessionId = "s", events = many })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync("/api/v1/usage", new { sessionId = "bad id!", events = new[] { View("runs", null, 1) } })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync("/api/v1/usage", new { sessionId = "s", events = Array.Empty<object>() })).StatusCode);
    }

    [Fact]
    public async Task The_report_range_is_checked()
    {
        using HttpClient admin = User("root2", "viewer", "admin");
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync("/api/v1/usage?from=2026-12-02T00:00:00Z&to=2026-12-01T00:00:00Z")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync("/api/v1/usage?from=2020-01-01T00:00:00Z&to=2026-12-01T00:00:00Z")).StatusCode);
    }
}
