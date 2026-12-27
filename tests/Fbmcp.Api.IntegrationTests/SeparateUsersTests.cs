// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Fbmcp.Api.Data;
using Fbmcp.Api.Hosting;
using Fbmcp.Api.Jobs;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Fbmcp.Api.IntegrationTests;

/// <summary>An installation whose users are strangers to each other.</summary>
public class SeparateUsersApi : ApiFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Access:SeparateUsers", "true");
    }

    public HttpClient User(string name, string role = "viewer")
    {
        HttpClient c = CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PortalToken([role], name));
        return c;
    }
}

/// <summary>The same, without the monitoring parts: how the real-estate cloud runs.</summary>
public sealed class NoMonitoringApi : SeparateUsersApi
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Monitoring:Enabled", "false");
    }
}

internal static partial class Routes
{
    /// <summary>Every /api/v1 call the host serves: its operation id (null: it has none), method and an address that fits its route.</summary>
    public static List<(string? Id, string Method, string Path)> Of(ApiFactory api) =>
    [
        .. api.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText?.TrimStart('/').StartsWith("api/v1/", StringComparison.Ordinal) == true)
            .Select(e => (
                e.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName,
                e.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods[0],
                "/" + Parameter().Replace(e.RoutePattern.RawText!.TrimStart('/'), m => m.Value.Contains(":guid", StringComparison.Ordinal) ? Guid.NewGuid().ToString() : "1"))),
    ];

    [GeneratedRegex(@"\{[^}]+\}")]
    private static partial Regex Parameter();
}

public class SeparateUsersTests(SeparateUsersApi api) : IClassFixture<SeparateUsersApi>
{
    private static object Dashboard(string title, string? visibility = null) => new { title, tiles = Array.Empty<object>(), visibility };

    private static object Report(string title, string? visibility = null) =>
        new { title, preset = "general", range = "last_7d", blocks = new[] { new { id = "b1", type = "text", text = "Hello" } }, status = "draft", visibility };

    private static async Task<string> Created(HttpClient c, string path, object body)
    {
        using HttpResponseMessage r = await c.PostAsJsonAsync(path, body);
        Assert.True(r.StatusCode == HttpStatusCode.Created, await r.Content.ReadAsStringAsync());
        return (await r.Content.ReadFromJsonAsync<JsonObject>())!["id"].S();
    }

    [Fact]
    public async Task A_dashboard_of_another_user_is_not_found_even_when_it_was_shared_before()
    {
        using HttpClient ann = api.User("ann");
        using HttpClient ben = api.User("ben");
        string id = await Created(ann, "/api/v1/dashboards", Dashboard("Mine"));
        Guid key = Guid.Parse(id);
        // As an installation left it that shared before: with everyone, and with ben by name.
        await api.WithDb(async db =>
        {
            await db.Dashboards.Where(d => d.Id == key).ExecuteUpdateAsync(x => x.SetProperty(d => d.Visibility, "everyone"));
            db.DashboardShares.Add(new DashboardShare { DashboardId = key, UserId = "user-ben", UserName = "ben", Access = "edit", CreatedAt = DateTimeOffset.UtcNow });
            return await db.SaveChangesAsync();
        });

        Assert.Empty((await ben.GetFromJsonAsync<JsonArray>("/api/v1/dashboards"))!);
        Assert.Equal(HttpStatusCode.NotFound, (await ben.GetAsync($"/api/v1/dashboards/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ben.PutAsJsonAsync($"/api/v1/dashboards/{id}", Dashboard("Taken"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ben.DeleteAsync($"/api/v1/dashboards/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ben.GetAsync($"/api/v1/dashboards/{id}/shares")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ben.PutAsJsonAsync($"/api/v1/dashboards/{id}/shares", new { shares = Array.Empty<object>() })).StatusCode);

        // Its owner still has it, as a private one.
        JsonObject mine = (await ann.GetFromJsonAsync<JsonArray>("/api/v1/dashboards"))!.Single()!.AsObject();
        Assert.Equal(("private", 0), (mine["visibility"].S(), mine["sharedWith"]!.GetValue<int>()));
        Assert.Empty((await ann.GetFromJsonAsync<JsonArray>($"/api/v1/dashboards/{id}/shares"))!);
    }

    [Fact]
    public async Task Staff_do_not_read_a_users_dashboards_and_reports_either()
    {
        using HttpClient cleo = api.User("cleo");
        using HttpClient admin = api.User("root", "admin");
        string dashboard = await Created(cleo, "/api/v1/dashboards", Dashboard("Mine"));
        string report = await Created(cleo, "/api/v1/report-documents", Report("Mine"));

        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/v1/dashboards/{dashboard}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/v1/report-documents/{report}")).StatusCode);
    }

    [Fact]
    public async Task A_dashboard_cannot_be_shared()
    {
        using HttpClient c = api.User("dora");
        using HttpResponseMessage created = await c.PostAsJsonAsync("/api/v1/dashboards", Dashboard("All", "everyone"));
        Assert.Equal(HttpStatusCode.BadRequest, created.StatusCode);
        Assert.NotNull((await created.Content.ReadFromJsonAsync<JsonObject>())!["errors"]!["visibility"]);

        string id = await Created(c, "/api/v1/dashboards", Dashboard("Mine", "private"));
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PutAsJsonAsync($"/api/v1/dashboards/{id}", Dashboard("All", "everyone"))).StatusCode);
        using HttpResponseMessage shared = await c.PutAsJsonAsync($"/api/v1/dashboards/{id}/shares", new { shares = new[] { new { userId = "user-bob", access = "view" } } });
        Assert.Equal(HttpStatusCode.BadRequest, shared.StatusCode);
        Assert.Equal(0, await api.WithDb(db => db.DashboardShares.CountAsync(s => s.DashboardId == Guid.Parse(id))));
    }

    [Fact]
    public async Task A_report_of_another_user_is_not_found_and_an_automatic_one_is_there_for_all()
    {
        using HttpClient eva = api.User("eva");
        using HttpClient finn = api.User("finn");
        string id = await Created(eva, "/api/v1/report-documents", Report("Mine"));
        Guid key = Guid.Parse(id);
        Guid automatic = Guid.CreateVersion7();
        await api.WithDb(async db =>
        {
            await db.ReportDocuments.Where(r => r.Id == key).ExecuteUpdateAsync(x => x.SetProperty(r => r.Visibility, "everyone"));
            ReportDocument made = await db.ReportDocuments.AsNoTracking().SingleAsync(r => r.Id == key);
            made.Id = automatic;
            made.OwnerId = "system";
            made.OwnerName = "fbmcp";
            made.Title = "The market last week";
            made.Workspace = "Dubai";
            made.Cadence = "weekly";
            made.ProducedAt = DateTimeOffset.UtcNow;
            db.ReportDocuments.Add(made);
            return await db.SaveChangesAsync();
        });

        JsonObject listed = (await finn.GetFromJsonAsync<JsonArray>("/api/v1/report-documents"))!.Single()!.AsObject();
        Assert.Equal((automatic.ToString(), 1), (listed["id"].S(), listed["blocks"]!.GetValue<int>()));
        Assert.Equal(HttpStatusCode.OK, (await finn.GetAsync($"/api/v1/report-documents/{automatic}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await finn.DeleteAsync($"/api/v1/report-documents/{automatic}")).StatusCode);

        Assert.Equal(HttpStatusCode.NotFound, (await finn.GetAsync($"/api/v1/report-documents/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await finn.GetAsync($"/api/v1/report-documents/{id}/export")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await finn.PutAsJsonAsync($"/api/v1/report-documents/{id}", Report("Taken"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await finn.DeleteAsync($"/api/v1/report-documents/{id}")).StatusCode);

        JsonArray mine = (await eva.GetFromJsonAsync<JsonArray>("/api/v1/report-documents"))!;
        Assert.Equal("private", mine.Single(r => r!["id"].S() == id)!["visibility"].S());
        Assert.Equal("private", (await eva.GetFromJsonAsync<JsonObject>($"/api/v1/report-documents/{id}"))!["visibility"].S());
        Assert.Equal(HttpStatusCode.BadRequest, (await eva.PutAsJsonAsync($"/api/v1/report-documents/{id}", Report("All", "everyone"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await eva.PostAsJsonAsync("/api/v1/report-documents", Report("All", "everyone"))).StatusCode);
    }

    /// <summary>A new call must say whose data it answers with, or this fails.</summary>
    [Fact]
    public void Every_call_is_listed_with_its_audience()
    {
        List<(string? Id, string Method, string Path)> routes = Routes.Of(api);
        Assert.True(routes.Count > 100, $"{routes.Count} calls");
        Assert.Equal([], routes.Where(r => r.Id is null).Select(r => $"{r.Method} {r.Path}"));
        Assert.Equal([], routes.Where(r => RouteAudiences.Of(r.Id!) is null).Select(r => $"{r.Method} {r.Path} {r.Id}"));
    }

    [Fact]
    public async Task A_customer_is_refused_on_every_staff_call_and_on_no_other()
    {
        using HttpClient c = api.User("gina");
        var wrong = new List<string>();
        foreach ((string? id, string method, string path) in Routes.Of(api))
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            // A form call answers 415 to JSON before it looks at the role.
            if (id is "uploadWorkflowFiles" or "runSandbox") request.Content = new MultipartFormDataContent { { new StringContent("x"), "x" } };
            else if (method is "POST" or "PUT") request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
            bool staff = RouteAudiences.Of(id!) == RouteAudience.Staff;
            // A live stream that is allowed answers only when something changes.
            if (id == "streamWork") continue;
            using HttpResponseMessage r = await c.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            if (staff != (r.StatusCode == HttpStatusCode.Forbidden)) wrong.Add($"{id}: {(int)r.StatusCode}");
        }
        Assert.Equal([], wrong);
    }

    [Fact]
    public async Task Customers_do_not_see_who_the_staff_are_and_what_the_agent_reads()
    {
        using HttpClient staff = api.User("olga", "operator");
        using HttpClient c = api.User("hugo");
        await Helpers.CreateWorkflow(api, "sales");
        using HttpClient agent = await api.IngestClient("a-names", "sales");
        await api.WithDb(async db =>
        {
            WorkflowRevision revision = await db.WorkflowRevisions.SingleAsync(r => r.WorkflowId == "sales");
            JsonObject config = JsonNode.Parse(revision.Config)!.AsObject();
            config["source"] = new JsonObject { ["kind"] = "api" };
            revision.Config = config.ToJsonString();
            db.WorkItems.Add(new WorkItem
            {
                WorkId = "w-names",
                WorkflowId = "sales",
                RequestedBy = "olga",
                Archives = ["/data/input/a.zip"],
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
            db.Runs.Add(new Run
            {
                RunId = "r-names",
                WorkflowId = "sales",
                AgentId = "a-names",
                Origin = "local",
                Status = "failed",
                CreatedAt = DateTimeOffset.UtcNow,
                Result = """{"error":"cannot read /data/input/a.zip"}""",
            });
            return await db.SaveChangesAsync();
        });

        JsonObject seen = (await c.GetFromJsonAsync<JsonObject>("/api/v1/work/w-names"))!;
        Assert.Equal("", seen["requestedBy"].S());
        Assert.Empty(seen["archives"]!.AsArray());
        string listed = await c.GetStringAsync("/api/v1/work");
        Assert.DoesNotContain("olga", listed, StringComparison.Ordinal);
        Assert.DoesNotContain("a.zip", listed, StringComparison.Ordinal);
        Assert.Equal("olga", (await staff.GetFromJsonAsync<JsonObject>("/api/v1/work/w-names"))!["requestedBy"].S());

        JsonObject run = (await c.GetFromJsonAsync<JsonObject>("/api/v1/runs/r-names"))!;
        Assert.Equal("failed", run["run"]!["status"].S());
        Assert.Null(run["result"]);
        Assert.NotNull((await staff.GetFromJsonAsync<JsonObject>("/api/v1/runs/r-names"))!["result"]);

        // Where a workflow's data comes from.
        static string? Source(JsonObject page) => page["items"]!.AsArray().Single(w => w!["id"].S() == "sales")!["source"]?.GetValue<string>();
        Assert.Null(Source((await c.GetFromJsonAsync<JsonObject>("/api/v1/workflows"))!));
        Assert.NotNull(Source((await staff.GetFromJsonAsync<JsonObject>("/api/v1/workflows"))!));

        JsonObject workflow = (await c.GetFromJsonAsync<JsonObject>("/api/v1/workflows/sales"))!;
        Assert.Equal("", workflow["updatedBy"].S());
        Assert.Null(workflow["config"]!["parse"]);
        JsonObject forStaff = (await staff.GetFromJsonAsync<JsonObject>("/api/v1/workflows/sales"))!;
        Assert.Equal("alice", forStaff["updatedBy"].S());
        Assert.NotNull(forStaff["config"]!["parse"]);
    }
}

public class NoMonitoringTests(NoMonitoringApi api) : IClassFixture<NoMonitoringApi>
{
    [Theory]
    [InlineData("alerts")]
    [InlineData("alerts/summary")]
    [InlineData("silences")]
    [InlineData("notifications/channels")]
    [InlineData("stream/alerts")]
    [InlineData("monitoring/status")]
    [InlineData("events/changes")]
    [InlineData("traces")]
    [InlineData("topology")]
    public async Task Monitoring_calls_do_not_exist_even_for_staff(string path)
    {
        using HttpClient admin = api.User("root", "admin");
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync("/api/v1/" + path)).StatusCode);
    }

    [Fact]
    public async Task Alerts_are_not_evaluated_and_the_rest_works()
    {
        Assert.DoesNotContain(api.Services.GetServices<IHostedService>(), j => j is AlertEvaluatorJob);
        using HttpClient c = api.User("iris");
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/api/v1/dashboards")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/api/v1/overview")).StatusCode);
    }
}

/// <summary>The settings as they are by default: nothing changes for an installation whose users work together.</summary>
public class UsersWorkingTogetherTests(ApiFactory api) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task Activity_alerts_and_sharing_stay()
    {
        Assert.Contains(api.Services.GetServices<IHostedService>(), j => j is AlertEvaluatorJob);
        using HttpClient c = api.PortalClient("viewer");
        foreach (string path in new[] { "activity", "audit/chains", "alerts", "traces/services?workspace=atm" })
        {
            Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/api/v1/" + path)).StatusCode);
        }
        using HttpResponseMessage r = await c.PostAsJsonAsync("/api/v1/dashboards", new { title = "All", tiles = Array.Empty<object>(), visibility = "everyone" });
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
    }
}
