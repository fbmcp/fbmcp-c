// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Fbmcp.Auth.Identity;
using Fbmcp.Auth.Tests;

namespace Fbmcp.Api.IntegrationTests;

public sealed class AssistantUsageTests(ApiFactory api) : IClassFixture<ApiFactory>
{
    private const string Path = "/internal/v1/assistant-usage";

    private HttpClient Assist(string caller = ServiceNames.Assist)
    {
        HttpClient c = api.CreateClient();
        c.DefaultRequestHeaders.Add(TestCaller.Header, caller);
        return c;
    }

    /// <summary>Sets tokens aside for one answer of <paramref name="user"/>.</summary>
    private static async Task<JsonObject> Reserve(HttpClient c, string user, long tokens = 100, long daily = 0, string model = "m1") =>
        (await (await c.PostAsJsonAsync($"{Path}/reservations", new { userId = user, userName = user + " name", model, tokens, dailyTokens = daily }))
            .EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonObject>())!;

    private static async Task<HttpStatusCode> Settle(HttpClient c, JsonObject reservation, long input, long output) =>
        (await c.PostAsJsonAsync($"{Path}/reservations/{(string)reservation["id"]!}/settle", new { inputTokens = input, outputTokens = output })).StatusCode;

    private static async Task<JsonObject> Budget(HttpClient c) => (await c.GetFromJsonAsync<JsonObject>("/api/v1/assistant/budget"))!;

    [Fact]
    public async Task Answers_add_up_per_user_model_and_day()
    {
        using HttpClient c = Assist();
        await Task.WhenAll(Enumerable.Range(0, 20).Select(async _ => Assert.Equal(HttpStatusCode.NoContent, await Settle(c, await Reserve(c, "u1"), 100, 5))));
        await Settle(c, await Reserve(c, "u1", model: "m2"), 7, -3);
        await Settle(c, await Reserve(c, "u2"), 1, 1);
        Assert.Equal(2107, (long)(await Reserve(c, "u1", daily: 1))["userToday"]!);

        JsonArray rows = (await c.GetFromJsonAsync<JsonArray>(Path))!;
        JsonNode first = rows.Single(r => (string)r!["userId"]! == "u1" && (string)r["model"]! == "m1")!;
        Assert.Equal((20, 2000, 100, "u1 name"), ((int)first["questions"]!, (int)first["inputTokens"]!, (int)first["outputTokens"]!, (string)first["userName"]!));

        // The next day starts at zero, and the old day is dropped after 90 days.
        api.Time.Offset += TimeSpan.FromDays(1);
        try
        {
            Assert.Equal(0, (long)(await Reserve(c, "u1"))["userToday"]!);
            api.Time.Offset += TimeSpan.FromDays(90);
            await Settle(c, await Reserve(c, "u3"), 1, 1);
            string[] kept = [.. (await c.GetFromJsonAsync<JsonArray>($"{Path}?days=90"))!.Select(r => (string)r!["userId"]!)];
            Assert.Contains("u3", kept);
            Assert.DoesNotContain("u1", kept);
        }
        finally
        {
            api.Time.Offset -= TimeSpan.FromDays(91);
        }
    }

    [Fact]
    public async Task Answers_asked_at_once_never_share_the_last_tokens()
    {
        using HttpClient c = Assist();
        JsonObject[] all = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Reserve(c, "crowd", tokens: 100, daily: 300)));
        Assert.Equal((3, 17), (all.Count(r => r["id"] is not null), all.Count(r => (string?)r["reached"] == "day")));

        // What was not used is free again. What nobody counted is not.
        Assert.Equal(HttpStatusCode.NoContent, await Settle(c, all.First(r => r["id"] is not null), 10, 0));
        JsonObject next = await Reserve(c, "crowd", tokens: 100, daily: 300);
        Assert.Equal((210, true), ((long)next["userToday"]!, next["id"] is not null));
    }

    [Fact]
    public async Task An_answer_is_counted_once_however_often_it_is_sent()
    {
        using HttpClient c = Assist();
        JsonObject r = await Reserve(c, "twice");
        HttpStatusCode[] sent = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Settle(c, r, 40, 2)));
        Assert.Equal((1, 4), (sent.Count(s => s == HttpStatusCode.NoContent), sent.Count(s => s == HttpStatusCode.NotFound)));
        Assert.Equal(42, (long)(await Reserve(c, "twice"))["userToday"]!);
    }

    [Fact]
    public async Task The_month_is_one_budget_for_everyone_and_admins_set_it()
    {
        using HttpClient c = Assist();
        using HttpClient admin = api.PortalClient("admin");
        // A month of its own, so the other tests' answers do not count.
        api.Time.Offset += TimeSpan.FromDays(400);
        try
        {
            Assert.Equal((50_000_000, 0, null), ((long)(await Budget(admin))["monthlyTokens"]!, (long)(await Budget(admin))["usedTokens"]!, await Budget(admin) is { } b ? b["updatedAt"] : null));
            HttpResponseMessage saved = await admin.PutAsJsonAsync("/api/v1/assistant/budget", new { monthlyTokens = 150 });
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
            JsonObject first = await Reserve(c, "a");
            await Reserve(c, "b");
            JsonObject refused = await Reserve(c, "c");
            Assert.Equal((null, "month"), (refused["id"], (string)refused["reached"]!));
            await Settle(c, first, 20, 10);
            Assert.Equal((130, 100), ((long)(await Budget(admin))["usedTokens"]!, (long)(await Budget(admin))["reservedTokens"]!));
            Assert.NotNull((await Reserve(c, "c"))["id"]);

            await admin.PutAsJsonAsync("/api/v1/assistant/budget", new { monthlyTokens = 0 });
            Assert.Equal("month", (string)(await Reserve(c, "d"))["reached"]!);

            // Yesterday's month is over.
            await admin.PutAsJsonAsync("/api/v1/assistant/budget", new { monthlyTokens = 150 });
            api.Time.Offset += TimeSpan.FromDays(31);
            Assert.Equal(0, (long)(await Budget(admin))["usedTokens"]!);
        }
        finally
        {
            await admin.PutAsJsonAsync("/api/v1/assistant/budget", new { monthlyTokens = 50_000_000 });
            api.Time.Offset = TimeSpan.Zero;
        }
        foreach (object wrong in new object[] { new { }, new { monthlyTokens = -1 }, new { monthlyTokens = 1_000_000_000_001 } })
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync("/api/v1/assistant/budget", wrong)).StatusCode);
        }
        using HttpClient op = api.PortalClient("operator");
        Assert.Equal(HttpStatusCode.Forbidden, (await op.GetAsync("/api/v1/assistant/budget")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await op.PutAsJsonAsync("/api/v1/assistant/budget", new { monthlyTokens = 1 })).StatusCode);
    }

    [Fact]
    public async Task Only_the_assistant_may_call_it()
    {
        using HttpClient wrong = Assist(ServiceNames.Query);
        Assert.Equal(HttpStatusCode.Forbidden, (await wrong.GetAsync(Path)).StatusCode);
        using HttpClient user = api.PortalClient("admin");
        object good = new { userId = "u1", model = "m", tokens = 1 };
        Assert.Equal(HttpStatusCode.Forbidden, (await user.PostAsJsonAsync($"{Path}/reservations", good)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.PostAsJsonAsync($"{Path}/reservations/{Guid.NewGuid()}/settle", new { inputTokens = 0 })).StatusCode);
        using HttpClient c = Assist();
        foreach (object bad in new object[] { new { userId = "", model = "m", tokens = 1 }, new { userId = "u", model = "", tokens = 1 }, new { userId = "u", model = "m", tokens = 0 }, new { userId = "u", model = "m", tokens = 1, dailyTokens = -1 } })
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync($"{Path}/reservations", bad)).StatusCode);
        }
    }
}
