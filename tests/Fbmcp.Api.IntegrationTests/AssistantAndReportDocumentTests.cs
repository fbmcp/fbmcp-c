// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace Fbmcp.Api.IntegrationTests;

public class AssistantAndReportDocumentTests(ApiFactory api) : IClassFixture<ApiFactory>
{
    private HttpClient User(string name, params string[] roles)
    {
        HttpClient c = api.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiFactory.PortalToken(roles, name));
        return c;
    }

    private static HttpRequestMessage Put(string url, object body, string? ifMatch)
    {
        var put = new HttpRequestMessage(HttpMethod.Put, url) { Content = JsonContent.Create(body) };
        if (ifMatch is not null) put.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        return put;
    }

    [Fact]
    public async Task Admins_save_a_verticals_prompt_viewers_read_it_and_a_stale_save_is_refused()
    {
        using HttpClient admin = User("olga", "admin");
        using HttpClient viewer = User("vera", "viewer");

        JsonArray all = (await viewer.GetFromJsonAsync<JsonArray>("/api/v1/assistant/prompts"))!;
        Assert.Equal(["monitoring", "schools", "hotels", "financial", "real-estate", "general"], all.Select(p => p!["preset"]!.GetValue<string>()));
        Assert.Null(all[2]!["starters"]);

        JsonObject hotels = (await viewer.GetFromJsonAsync<JsonObject>("/api/v1/assistant/prompts/hotels"))!;
        string etag = hotels["eTag"]!.GetValue<string>();
        Assert.Equal(0, hotels["version"]!.GetValue<int>());

        var body = new { instructions = "Say RevPAR, not revenue per room.\r\nOur year starts in April.", starters = new[] { "  How was occupancy last week? ", "how was occupancy last week?" } };
        using HttpClient op = User("oscar", "operator");
        foreach (HttpClient other in new[] { viewer, op })
        {
            using HttpResponseMessage denied = await other.SendAsync(Put("/api/v1/assistant/prompts/hotels", body, etag));
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        }
        using (HttpResponseMessage saved = await admin.SendAsync(Put("/api/v1/assistant/prompts/hotels", body, etag)))
        {
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
            JsonObject s = (await saved.Content.ReadFromJsonAsync<JsonObject>())!;
            Assert.Equal("Say RevPAR, not revenue per room.\nOur year starts in April.", s["instructions"]!.GetValue<string>());
            Assert.Equal(["How was occupancy last week?"], s["starters"]!.AsArray().Select(q => q!.GetValue<string>()));
            Assert.Equal("olga", s["updatedBy"]!.GetValue<string>());
        }
        using (HttpResponseMessage stale = await admin.SendAsync(Put("/api/v1/assistant/prompts/hotels", body, etag)))
        {
            Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        }
        using (HttpResponseMessage tooLong = await admin.SendAsync(Put("/api/v1/assistant/prompts/hotels", new { instructions = new string('x', 2001) }, null)))
        {
            Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        }
        using (HttpResponseMessage unknown = await viewer.GetAsync("/api/v1/assistant/prompts/casinos"))
        {
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        }
    }

    [Fact]
    public async Task Users_rate_answers_and_only_admins_read_the_ratings()
    {
        using HttpClient viewer = User("vic", "viewer");
        using HttpClient admin = User("ada", "admin");
        using (HttpResponseMessage bad = await viewer.PostAsJsonAsync("/api/v1/assistant/feedback", new { rating = "meh", question = "q" }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        }
        using (HttpResponseMessage ok = await viewer.PostAsJsonAsync("/api/v1/assistant/feedback",
            new { rating = "down", preset = "schools", model = "qwen3", question = "Average grade per school?", answer = "**Mostly A.**", comment = "wrong school" }))
        {
            Assert.Equal(HttpStatusCode.NoContent, ok.StatusCode);
        }
        using (HttpResponseMessage denied = await viewer.GetAsync("/api/v1/assistant/feedback"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        }
        JsonObject page = (await admin.GetFromJsonAsync<JsonObject>("/api/v1/assistant/feedback?rating=down&preset=schools"))!;
        Assert.True(page["down"]!.GetValue<int>() >= 1);
        JsonNode first = page["items"]!.AsArray()[0]!;
        Assert.Equal("vic", first["userName"]!.GetValue<string>());
        Assert.Equal("wrong school", first["comment"]!.GetValue<string>());
    }

    private static object Report(string title, string status = "draft", string visibility = "private") => new
    {
        title,
        preset = "monitoring",
        range = "last_7d",
        status,
        visibility,
        blocks = new object[]
        {
            new { id = "h1", type = "heading", text = "Summary", level = 1 },
            new { id = "p1", type = "text", text = "**Errors fell 12%.**", ai = true, sources = new[] { "count_matches atm last_7d" } },
            new { id = "c1", type = "chart", title = "Errors", spec = new { kind = "total", title = "Errors", range = "last_7d" }, snapshot = new { total = 42 } },
            new { id = "t1", type = "table", title = "Top", columns = new[] { "Terminal", "Errors" }, rows = new[] { new[] { "T-1", "9" } } },
            new { id = "k1", type = "kpis", kpis = new[] { new { label = "Errors", value = "1,204", note = "-12%" } } },
            new { id = "b1", type = "pageBreak" },
        },
    };

    [Fact]
    public async Task A_user_saves_a_report_others_read_it_only_when_shared_and_only_the_owner_changes_it()
    {
        using HttpClient owner = User("rita", "viewer");
        using HttpClient other = User("sam", "viewer");

        using HttpResponseMessage created = await owner.PostAsJsonAsync("/api/v1/report-documents", Report("Weekly"));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        JsonObject r = (await created.Content.ReadFromJsonAsync<JsonObject>())!;
        string id = r["id"]!.GetValue<string>();
        string etag = r["eTag"]!.GetValue<string>();
        Assert.Equal(6, r["blocks"]!.AsArray().Count);
        Assert.Equal(42, r["blocks"]![2]!["snapshot"]!["total"]!.GetValue<int>());
        Assert.Null(r["finalizedAt"]);

        using (HttpResponseMessage hidden = await other.GetAsync($"/api/v1/report-documents/{id}"))
        {
            Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        }

        using (HttpResponseMessage final = await owner.SendAsync(Put($"/api/v1/report-documents/{id}", Report("Weekly", "final", "everyone"), etag)))
        {
            Assert.Equal(HttpStatusCode.OK, final.StatusCode);
            JsonObject f = (await final.Content.ReadFromJsonAsync<JsonObject>())!;
            Assert.Equal("final", f["status"]!.GetValue<string>());
            Assert.NotNull(f["finalizedAt"]);
        }
        using (HttpResponseMessage stale = await owner.SendAsync(Put($"/api/v1/report-documents/{id}", Report("Weekly"), etag)))
        {
            Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        }

        JsonArray list = (await other.GetFromJsonAsync<JsonArray>("/api/v1/report-documents"))!;
        JsonNode shared = list.Single(x => x!["id"]!.GetValue<string>() == id)!;
        Assert.False(shared["mine"]!.GetValue<bool>());
        Assert.Equal(6, shared["blocks"]!.GetValue<int>());

        using (HttpResponseMessage forbidden = await other.SendAsync(Put($"/api/v1/report-documents/{id}", Report("Mine now"), null)))
        {
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        }
        using (HttpResponseMessage noDelete = await other.DeleteAsync($"/api/v1/report-documents/{id}"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, noDelete.StatusCode);
        }
        using (HttpResponseMessage deleted = await owner.DeleteAsync($"/api/v1/report-documents/{id}"))
        {
            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        }
    }

    [Fact]
    public async Task A_report_with_wrong_blocks_names_each_wrong_field()
    {
        using HttpClient c = User("rita", "viewer");
        var body = new
        {
            title = "Bad",
            blocks = new object[]
            {
                new { id = "a", type = "heading", text = "Two\nlines" },
                new { id = "a", type = "text", text = "dup" },
                new { id = "c", type = "chart", spec = new { kind = "total", title = "x", range = "last_999999d" } },
                new { id = "t", type = "table", columns = new[] { "A", "B" }, rows = new[] { new[] { "1" } } },
                new { id = "z", type = "video" },
            },
        };
        using HttpResponseMessage res = await c.PostAsJsonAsync("/api/v1/report-documents", body);
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        JsonObject errors = (JsonObject)(await res.Content.ReadFromJsonAsync<JsonObject>())!["errors"]!;
        Assert.Contains("blocks[0].text", errors.Select(e => e.Key));
        Assert.Contains("blocks[1].id", errors.Select(e => e.Key));
        Assert.Contains("blocks[2].spec.range", errors.Select(e => e.Key));
        Assert.Contains("blocks[3].rows", errors.Select(e => e.Key));
        Assert.Contains("blocks[4].type", errors.Select(e => e.Key));
    }
}
