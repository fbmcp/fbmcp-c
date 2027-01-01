// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Fbmcp.Api.Core.Agents;
using Fbmcp.Api.Data;
using Fbmcp.Api.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Fbmcp.Api.IntegrationTests;

/// <summary>Rounds of the alert job as the host runs them: without a request, so without its license check.</summary>
public class AlertEvaluatorJobTests(ApiFactory api) : IClassFixture<ApiFactory>
{
    internal static AlertEvaluatorJob JobOf(ApiFactory api) => api.Services.GetServices<IHostedService>().OfType<AlertEvaluatorJob>().Single();

    [Fact]
    public async Task A_round_raises_an_alert_for_an_agent_that_never_checked_in()
    {
        // Without a monitoring workflow there is nothing to watch.
        await api.WithScope(sp => sp.GetRequiredService<AgentRegistry>().CreateAsync("silent-agent", null, "tests", default));
        // The agent of the uploads runs only during one, so nobody misses it.
        await api.WithScope(sp => sp.GetRequiredService<AgentRegistry>().CreateAsync("portal-upload", null, "tests", default));
        Assert.Equal(0, await JobOf(api).RunOnceAsync(CancellationToken.None));

        JsonObject config = Helpers.Workflow("alert-errors");
        config["dataset"] = JsonNode.Parse("""
            { "shape": "events", "source": { "label": "Terminal" }, "fields": {},
              "dashboard": { "preset": "monitoring", "role": "errors", "title": "Machines", "slots": {} } }
            """);
        using HttpClient admin = api.PortalClient("admin");
        using var req = new HttpRequestMessage(HttpMethod.Put, "/api/v1/workflows/alert-errors/config") { Content = JsonContent.Create(new { config }) };
        req.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
        using HttpResponseMessage r = await admin.SendAsync(req);
        Assert.True(r.StatusCode == HttpStatusCode.OK, await r.Content.ReadAsStringAsync());

        Assert.Equal(1, await JobOf(api).RunOnceAsync(CancellationToken.None));
        AlertInstance alert = await api.WithDb(db => db.AlertInstances.AsNoTracking().SingleAsync());
        Assert.Equal(("agent_offline", "silent-agent", "firing"), (alert.SignalKey, alert.Entity, alert.State));

        // The next round finds the same alert again and adds nothing.
        Assert.Equal(0, await JobOf(api).RunOnceAsync(CancellationToken.None));
    }
}

/// <summary>Without usable licenses no alert is evaluated.</summary>
public class UnlicensedAlertEvaluatorJobTests(UnlicensedApiFactory api) : IClassFixture<UnlicensedApiFactory>
{
    [Fact]
    public async Task No_round_runs_without_a_license() =>
        Assert.Null(await AlertEvaluatorJobTests.JobOf(api).RunOnceAsync(CancellationToken.None));
}
