// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Fbmcp.Api.Operator;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.IntegrationTests;

/// <summary>The API where files may be uploaded in the portal, with the fake fbmcp-w.</summary>
public sealed class UploadApiFactory : ApiFactory
{
    /// <summary>Its own, because every API that starts empties its upload folder.</summary>
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fbmcpc_test_upload_" + Guid.NewGuid().ToString("N")[..12]);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("PortalIngest:Enabled", "true");
        builder.UseSetting("PortalIngest:SelfBaseUrl", "http://127.0.0.1:9");
        builder.UseSetting("PortalIngest:FbmcpWPath", SandboxApiFactory.FakeFbmcpW);
        builder.UseSetting("PortalIngest:InstanceConfig", Path.Combine(AppContext.BaseDirectory, "sandbox-instance.json"));
        builder.UseSetting("PortalIngest:TempDir", _root);
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
        GC.SuppressFinalize(this);
    }
}

public sealed class UploadTests(UploadApiFactory api) : IClassFixture<UploadApiFactory>
{
    [Fact]
    public async Task An_uploaded_file_starts_a_run_of_its_workflow()
    {
        using HttpClient c = api.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiFactory.PortalToken(["admin"], "upload"));
        using var store = new HttpRequestMessage(HttpMethod.Put, "/api/v1/workflows/upload-lines/config")
        {
            Content = JsonContent.Create(new { config = new { schemaVersion = 10, id = "upload-lines", extract = new { kind = "zip" }, parse = new { parser = "lines" }, report = new { attributes = new[] { "line" } } } }),
        };
        store.Headers.TryAddWithoutValidation("If-None-Match", "*");
        using HttpResponseMessage stored = await c.SendAsync(store);
        Assert.True(stored.IsSuccessStatusCode, await stored.Content.ReadAsStringAsync());

        using var files = new MultipartFormDataContent { { new ByteArrayContent([1, 2, 3]), "files", "a.zip" } };
        using HttpResponseMessage started = await c.PostAsync("/api/v1/workflows/upload-lines/ingest", files);
        Assert.Equal(HttpStatusCode.Accepted, started.StatusCode);
        string run = (string)(await started.Content.ReadFromJsonAsync<JsonNode>())!["runId"]!;
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync($"/api/v1/runs/{run}")).StatusCode);
        Assert.Equal(["upload-lines"], (await api.WithDb(db => db.Agents.AsNoTracking().SingleAsync(x => x.Id == "portal-upload"))).Workflows);
    }

    [Fact]
    public void Its_rows_come_back_through_the_port_that_asks_for_no_certificate()
    {
        Assert.Equal("http://127.0.0.1:5080", WorkflowAndWorkEndpoints.ResolveSelfBaseUrl(null, ["https://[::]:5081", "http://127.0.0.1:5080"]));
        Assert.Equal("http://127.0.0.1:9", WorkflowAndWorkEndpoints.ResolveSelfBaseUrl("http://127.0.0.1:9/", ["http://127.0.0.1:5080"]));
        Assert.Throws<InvalidOperationException>(() => WorkflowAndWorkEndpoints.ResolveSelfBaseUrl("", ["https://[::]:5081"]));
    }
}
