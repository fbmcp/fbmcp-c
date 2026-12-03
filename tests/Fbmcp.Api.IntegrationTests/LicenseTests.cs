// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fbmcp.Api.Core.Licensing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Fbmcp.Api.IntegrationTests;

/// <summary>Tokens of fbmcp-l's golden vectors (tests/TestData/licenses).</summary>
internal static class TestLicenses
{
    public static string Token(string product, string caseName)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "TestData", "licenses", $"{product}.vectors.json");
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
        return doc.RootElement.GetProperty("cases").EnumerateArray()
            .Single(c => c.GetProperty("name").GetString() == caseName).GetProperty("token").GetString()!;
    }
}

/// <summary>The host with no licenses at start.</summary>
public sealed class UnlicensedApiFactory : ApiFactory
{
    protected override bool Licensed => false;
}

public class LicensedApiTests(ApiFactory api) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task Status_shows_both_licenses_and_the_agents()
    {
        using HttpClient agent = await api.AgentClient("lic-agent");
        using HttpResponseMessage reg = await agent.PostAsJsonAsync("/agents/lic-agent/register", new
        {
            agentId = "lic-agent",
            sessionId = "s1",
            workflows = Array.Empty<string>(),
            maxConcurrentRuns = 1,
            licenses = new
            {
                fbmcpW = new { product = "fbmcp-w", state = "ExpiringSoon", usable = true, inGrace = false, expiringSoon = true, expiresAt = 1_800_000_000L, customer = "Acme", licenseId = "lic_w" },
                fbme = new { product = "fbme", state = "Valid", usable = true, inGrace = false, expiringSoon = false },
            },
        });
        Assert.Equal(HttpStatusCode.NoContent, reg.StatusCode);

        using HttpClient viewer = api.PortalClient("viewer");
        JsonObject body = (await viewer.GetFromJsonAsync<JsonObject>("/api/v1/licenses"))!;

        Assert.Equal("Valid", body["fbmcpC"]!["state"]!.GetValue<string>());
        Assert.Equal("Valid", body["daph"]!["state"]!.GetValue<string>());
        Assert.Equal("file", body["daph"]!["source"]!.GetValue<string>());
        JsonNode row = body["agents"]!.AsArray().Single(a => a!["agentId"]!.GetValue<string>() == "lic-agent")!;
        Assert.Equal("ExpiringSoon", row["licenses"]!["fbmcpW"]!["state"]!.GetValue<string>());
        Assert.Equal("lic_w", row["licenses"]!["fbmcpW"]!["licenseId"]!.GetValue<string>());

        JsonObject agentDto = (await viewer.GetFromJsonAsync<JsonObject>("/api/v1/agents/lic-agent"))!;
        Assert.Equal("fbme", agentDto["licenses"]!["fbme"]!["product"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_portal_can_fetch_daphs_token()
    {
        using HttpClient viewer = api.PortalClient("viewer");
        JsonObject body = (await viewer.GetFromJsonAsync<JsonObject>("/api/v1/licenses/daph/token"))!;
        Assert.Equal(TestLicenses.Token("daph", "valid_perpetual"), body["token"]!.GetValue<string>());
    }

    [Fact]
    public async Task Ready_is_healthy_with_a_license()
    {
        using HttpClient c = api.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/health/ready")).StatusCode);
    }

    [Fact]
    public async Task Anonymous_callers_get_401_not_the_license_state()
    {
        using HttpClient c = api.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.GetAsync("/api/v1/licenses")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.GetAsync("/api/v1/workflows")).StatusCode);
    }
}

/// <summary>Tests that change the licenses: each starts its own host and database.</summary>
public class UnlicensedApiTests
{
    private static async Task<UnlicensedApiFactory> Start()
    {
        var f = new UnlicensedApiFactory();
        await f.InitializeAsync();
        return f;
    }

    private static async Task Stop(UnlicensedApiFactory f) => await ((IAsyncLifetime)f).DisposeAsync();

    private static async Task<HttpResponseMessage> Put(HttpClient c, string product, string token) =>
        await c.PutAsJsonAsync($"/api/v1/licenses/{product}", new { token });

    [Fact]
    public async Task Without_licenses_the_apis_refuse_and_say_why()
    {
        UnlicensedApiFactory api = await Start();
        try
        {
            using HttpClient viewer = api.PortalClient("viewer");
            using HttpResponseMessage refused = await viewer.GetAsync("/api/v1/workflows");
            Assert.Equal(HttpStatusCode.PaymentRequired, refused.StatusCode);
            JsonObject problem = (await refused.Content.ReadFromJsonAsync<JsonObject>())!;
            Assert.Equal("fbmcp-c", problem["product"]!.GetValue<string>());
            Assert.Equal("Missing", problem["state"]!.GetValue<string>());

            // The portal can still sign in and show the license page.
            Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("/api/v1/me")).StatusCode);
            JsonObject status = (await viewer.GetFromJsonAsync<JsonObject>("/api/v1/licenses"))!;
            Assert.False(status["fbmcpC"]!["usable"]!.GetValue<bool>());
            Assert.Equal("none", status["daph"]!["source"]!.GetValue<string>());

            using HttpClient agent = await api.AgentClient("unlicensed-agent");
            Assert.Equal(HttpStatusCode.Forbidden, (await agent.GetAsync("/agents/unlicensed-agent/work")).StatusCode);
            using HttpClient anon = api.CreateClient();
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await anon.GetAsync("/health/ready")).StatusCode);
        }
        finally
        {
            await Stop(api);
        }
    }

    [Fact]
    public async Task An_admin_upload_unlocks_the_apis_and_is_logged_without_the_token()
    {
        UnlicensedApiFactory api = await Start();
        try
        {
            using HttpClient admin = api.PortalClient("admin");
            string fbmcpC = TestLicenses.Token("fbmcp-c", "valid_perpetual");
            using HttpResponseMessage put = await Put(admin, "fbmcp-c", fbmcpC);
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);
            JsonObject dto = (await put.Content.ReadFromJsonAsync<JsonObject>())!;
            Assert.Equal("database", dto["source"]!.GetValue<string>());
            Assert.Equal("lic_valid_perpetual", dto["licenseId"]!.GetValue<string>());

            // fbmcp-c alone: the agent API works, the operator API still needs daph.
            using HttpClient agent = await api.AgentClient("licensed-agent");
            Assert.NotEqual(HttpStatusCode.Forbidden, (await agent.GetAsync("/agents/licensed-agent/work")).StatusCode);
            using HttpResponseMessage stillRefused = await admin.GetAsync("/api/v1/workflows");
            Assert.Equal(HttpStatusCode.PaymentRequired, stillRefused.StatusCode);
            Assert.Equal("daph", (await stillRefused.Content.ReadFromJsonAsync<JsonObject>())!["product"]!.GetValue<string>());

            Assert.Equal(HttpStatusCode.OK, (await Put(admin, "daph", TestLicenses.Token("daph", "valid_perpetual"))).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/v1/workflows")).StatusCode);

            List<Data.PortalAction> actions = await api.WithDb(db => db.PortalActions.Where(a => a.Action == "license.updated").OrderBy(a => a.Id).ToListAsync());
            Assert.Equal(["fbmcp-c", "daph"], actions.Select(a => a.TargetId));
            Assert.DoesNotContain(fbmcpC.Split('.')[2], actions[0].Data!, StringComparison.Ordinal);
        }
        finally
        {
            await Stop(api);
        }
    }

    [Theory]
    [InlineData("fbmcp-c", "fbmcp-c", "wrong_product", "WrongProduct")]
    [InlineData("fbmcp-c", "daph", "valid_perpetual", "InvalidSignature")]
    [InlineData("daph", "daph", "expired_past_grace", "Expired")]
    [InlineData("fbmcp-c", "fbmcp-c", "tampered_signature", "InvalidSignature")]
    [InlineData("daph", "daph", "malformed_prefix", "InvalidFormat")]
    public async Task Uploads_that_can_never_work_are_refused(string product, string vectorsOf, string caseName, string state)
    {
        UnlicensedApiFactory api = await Start();
        try
        {
            using HttpClient admin = api.PortalClient("admin");
            using HttpResponseMessage r = await Put(admin, product, TestLicenses.Token(vectorsOf, caseName));
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
            Assert.Equal(state, (await r.Content.ReadFromJsonAsync<JsonObject>())!["state"]!.GetValue<string>());
            Assert.Equal(0, await api.WithDb(db => db.Licenses.CountAsync()));
        }
        finally
        {
            await Stop(api);
        }
    }

    [Fact]
    public async Task Only_admins_upload_and_only_known_products()
    {
        UnlicensedApiFactory api = await Start();
        try
        {
            using HttpClient op = api.PortalClient("operator");
            Assert.Equal(HttpStatusCode.Forbidden, (await Put(op, "fbmcp-c", TestLicenses.Token("fbmcp-c", "valid_perpetual"))).StatusCode);
            using HttpClient admin = api.PortalClient("admin");
            Assert.Equal(HttpStatusCode.NotFound, (await Put(admin, "fbmp", TestLicenses.Token("fbmcp-c", "valid_perpetual"))).StatusCode);
        }
        finally
        {
            await Stop(api);
        }
    }

    [Fact]
    public async Task Setting_the_clock_back_is_clock_skew()
    {
        UnlicensedApiFactory api = await Start();
        try
        {
            using HttpClient admin = api.PortalClient("admin");
            Assert.Equal(HttpStatusCode.OK, (await Put(admin, "fbmcp-c", TestLicenses.Token("fbmcp-c", "valid_perpetual"))).StatusCode);
            LicenseService licenses = api.Services.GetRequiredService<LicenseService>();
            Assert.Equal(LicenseState.Valid, licenses.Current("fbmcp-c").Result.State);

            api.Time.Offset = TimeSpan.FromDays(-3);
            await licenses.RefreshAsync(default);

            Assert.Equal(LicenseState.ClockSkew, licenses.Current("fbmcp-c").Result.State);
        }
        finally
        {
            await Stop(api);
        }
    }
}
