// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Fbmcp.Api.Core;

namespace Fbmcp.Api.IntegrationTests;

/// <summary>A workflow's dataset block and the personal fields it masks.</summary>
public class DatasetTests(ApiFactory api) : IClassFixture<ApiFactory>
{
    private static string NewRun() => Ids.NewUlid(DateTimeOffset.UtcNow);

    private async Task StoreKyc(string id)
    {
        JsonObject config = Helpers.Workflow(id);
        config["schemaVersion"] = 10;
        config["dataset"] = new JsonObject
        {
            ["shape"] = "records",
            ["key"] = "student_id",
            ["fields"] = new JsonObject { ["student_id"] = "id", ["school"] = "dimension", ["name"] = "personal", ["email"] = "personal" },
            ["source"] = new JsonObject { ["label"] = "School" },
        };
        using HttpClient portal = api.PortalClient("admin");
        using var req = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/workflows/{id}/config") { Content = JsonContent.Create(new { config }) };
        req.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
        using HttpResponseMessage r = await portal.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        JsonObject stored = (await r.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.DoesNotContain(stored["warnings"]!.AsArray(), w => w!.GetValue<string>().Contains("dataset", StringComparison.Ordinal)
            || w.GetValue<string>().Contains("schemaVersion", StringComparison.Ordinal));
    }

    private async Task<string> IngestStudent(string workflow, string agent)
    {
        using HttpClient a = await api.IngestClient(agent, workflow);
        string runId = NewRun();
        JsonObject row = Rows.Detail(agent, runId, "STU-1,GP,\"Ana \"\"Bo\"\", Jr\",ana@example.org", ts: null, attrs: new JsonObject
        {
            ["student_id"] = "STU-1",
            ["school"] = "GP",
            ["name"] = "Ana \"Bo\", Jr",
            ["email"] = "ana@example.org",
        });
        row["workflow"] = workflow;
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/rows", Rows.Batch(0, row))).StatusCode);
        return runId;
    }

    [Fact]
    public async Task The_workflow_list_carries_the_dataset()
    {
        await StoreKyc("wf-ds-list");
        using HttpClient viewer = api.PortalClient("viewer");
        JsonObject page = (await viewer.GetFromJsonAsync<JsonObject>("/api/v1/workflows?pageSize=500"))!;
        JsonObject wf = page["items"]!.AsArray().Single(w => w!["id"].S() == "wf-ds-list")!.AsObject();
        Assert.Equal("records", wf["dataset"]!["shape"].S());
        Assert.Equal("School", wf["dataset"]!["source"]!["label"].S());
    }

    [Fact]
    public async Task The_workflow_list_carries_the_domain_and_filters_by_it()
    {
        await StoreKyc("wf-ds-preset");
        await Helpers.CreateWorkflow(api, "wf-ds-plain");
        using HttpClient viewer = api.PortalClient("viewer");

        JsonObject all = (await viewer.GetFromJsonAsync<JsonObject>("/api/v1/workflows?pageSize=500"))!;
        Assert.Equal("schools", all["items"]!.AsArray().Single(w => w!["id"].S() == "wf-ds-preset")!["preset"].S());
        Assert.Equal("monitoring", all["items"]!.AsArray().Single(w => w!["id"].S() == "wf-ds-plain")!["preset"].S());

        JsonObject schools = (await viewer.GetFromJsonAsync<JsonObject>("/api/v1/workflows?preset=schools&pageSize=500"))!;
        Assert.Contains(schools["items"]!.AsArray(), w => w!["id"].S() == "wf-ds-preset");
        Assert.All(schools["items"]!.AsArray(), w => Assert.Equal("schools", w!["preset"].S()));
        Assert.Equal(schools["items"]!.AsArray().Count, schools["total"]!.GetValue<int>());

        Assert.Equal(HttpStatusCode.BadRequest, (await viewer.GetAsync("/api/v1/workflows?preset=general")).StatusCode);
    }

    [Fact]
    public async Task Personal_fields_are_masked_for_everyone_but_admins()
    {
        await StoreKyc("wf-ds-mask");
        string runId = await IngestStudent("wf-ds-mask", "ds-mask");

        using HttpClient viewer = api.PortalClient("viewer");
        JsonObject row = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/rows?runId={runId}"))!["items"]![0]!.AsObject();
        Assert.Equal("•••", row["attrs"]!["name"].S());
        Assert.Equal("•••", row["attrs"]!["email"].S());
        Assert.Equal("STU-1", row["attrs"]!["student_id"].S());
        Assert.Equal("STU-1,GP,\"•••\",•••", row["raw"].S());
        Assert.Equal(["email", "name"], row["masked"]!.AsArray().Select(m => m.S()));

        JsonObject one = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/rows/{row["id"]!.GetValue<long>()}"))!;
        Assert.Equal("•••", one["attrs"]!["name"].S());
        using HttpClient op = api.PortalClient("operator");
        Assert.Equal("•••", (await op.GetFromJsonAsync<JsonObject>($"/api/v1/rows/{row["id"]!.GetValue<long>()}"))!["attrs"]!["name"].S());
        Assert.Equal("•••", (await op.GetFromJsonAsync<JsonObject>($"/api/v1/rows?runId={runId}"))!["items"]![0]!["attrs"]!["name"].S());

        using HttpClient admin = api.PortalClient("admin");
        JsonObject plain = (await admin.GetFromJsonAsync<JsonObject>($"/api/v1/rows?runId={runId}"))!["items"]![0]!.AsObject();
        Assert.Equal("Ana \"Bo\", Jr", plain["attrs"]!["name"].S());
        Assert.Empty(plain["masked"]!.AsArray());
    }

    [Fact]
    public async Task Personal_fields_cannot_be_probed_by_filters()
    {
        await StoreKyc("wf-ds-probe");
        string runId = await IngestStudent("wf-ds-probe", "ds-probe");
        string filter = Uri.EscapeDataString("""{"name":"Ana"}""");

        using HttpClient viewer = api.PortalClient("viewer");
        Assert.Equal(HttpStatusCode.BadRequest, (await viewer.GetAsync($"/api/v1/rows?workflow=wf-ds-probe&attrs={filter}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync($"/api/v1/rows?workflow=wf-ds-probe&attrs={Uri.EscapeDataString("""{"school":"GP"}""")}")).StatusCode);
        string range = "from=2026-01-01T00:00:00Z&to=2027-01-01T00:00:00Z";
        Assert.Equal(HttpStatusCode.BadRequest, (await viewer.GetAsync($"/api/v1/rows/series?workflow=wf-ds-probe&attr=email&{range}")).StatusCode);

        using HttpClient admin = api.PortalClient("admin");
        JsonObject found = (await admin.GetFromJsonAsync<JsonObject>($"/api/v1/rows?runId={runId}&attrs={filter}"))!;
        Assert.Equal(0, found["total"]!.GetValue<int>()); // "Ana" is not the whole value; the filter itself works for admins.
    }

    [Fact]
    public async Task Without_a_workflow_filter_every_workflow_is_masked()
    {
        await StoreKyc("wf-ds-any");
        await IngestStudent("wf-ds-any", "ds-any");
        string range = "from=2026-01-01T00:00:00Z&to=2027-01-01T00:00:00Z";

        using HttpClient viewer = api.PortalClient("viewer");
        JsonArray items = (await viewer.GetFromJsonAsync<JsonObject>("/api/v1/rows?text=STU-1&pageSize=200"))!["items"]!.AsArray();
        JsonObject[] students = [.. items.Select(i => i!.AsObject()).Where(i => i["workflow"].S() == "wf-ds-any")];
        Assert.NotEmpty(students);
        Assert.All(students, s => Assert.Equal("•••", s["attrs"]!["name"].S()));

        string filter = Uri.EscapeDataString("""{"name":"x"}""");
        Assert.Equal(HttpStatusCode.BadRequest, (await viewer.GetAsync($"/api/v1/rows?attrs={filter}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await viewer.GetAsync($"/api/v1/rows/series?attr=email&{range}")).StatusCode);

        JsonArray attrs = (await viewer.GetFromJsonAsync<JsonArray>($"/api/v1/rows/attrs?{range}"))!;
        Assert.DoesNotContain(attrs, a => a!["attr"].S() is "name" or "email");
    }

    [Fact]
    public async Task A_short_personal_value_masks_the_whole_line()
    {
        (JsonObject attrs, string raw, IReadOnlyList<string> masked) = Fbmcp.Api.Core.Configs.PersonalMask.Apply(
            new JsonObject { ["initials"] = "AB", ["school"] = "GP" }, "AB,GP", new HashSet<string> { "initials" });
        Assert.Equal("•••", raw);
        Assert.Equal(["initials", "raw"], masked);
        Assert.Equal("GP", attrs["school"].S());
        await Task.CompletedTask;
    }
}
