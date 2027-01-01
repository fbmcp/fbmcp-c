// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using Fbmcp.Api.Core;
using Fbmcp.Api.Core.Ingest;
using Fbmcp.Api.Core.Sandbox;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Fbmcp.Api.Tests;

public class PortalIngestTests
{
    [Fact]
    public void SafeUploadName_strips_paths_sanitizes_and_deduplicates_collisions()
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Assert.Equal("atm_1.zip", PortalIngestService.SafeUploadName(@"C:\fakepath\atm 1.zip", used));
        Assert.Equal("atm_1_2.zip", PortalIngestService.SafeUploadName("../dir/atm 1.zip", used));
        Assert.Equal("upload.bin", PortalIngestService.SafeUploadName("..", used));
    }

    [Fact]
    public void RewriteWorkflowForPortal_injects_env_token_placeholder_without_literal_secret()
    {
        var workflow = JsonNode.Parse("""
            {
              "schemaVersion": 10,
              "id": "atm",
              "extract": { "kind": "zip" },
              "parse": { "parser": "lines" },
              "report": {
                "reporters": [
                  { "type": "http", "url": "https://old.example/ingest/rows", "auth": { "type": "bearer", "token": "old-secret" } },
                  { "type": "file", "path": "./out.ndjson" }
                ]
              },
              "summary": { "reporters": [ { "type": "http", "url": "https://old.example/ingest/summaries", "body": { "mode": "batch" } } ] },
              "rules": [ { "name": "r", "reporters": [ { "type": "http", "url": "https://elsewhere.test/hook" } ] } ]
            }
            """)!.AsObject();

        JsonObject rewritten = PortalIngestService.RewriteWorkflowForPortal(workflow, "http://127.0.0.1:5000", "TERM-99");
        string serialized = rewritten.ToJsonString();

        Assert.DoesNotContain("old-secret", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("old.example", serialized, StringComparison.Ordinal);
        JsonNode summaries = rewritten["summary"]!["reporters"]![0]!;
        Assert.Equal(("http://127.0.0.1:5000/ingest/summaries", "${env:FBMCP_PORTAL_TOKEN}", "batch"),
            ((string?)summaries["url"], (string?)summaries["auth"]!["token"], (string?)summaries["body"]!["mode"]));
        Assert.Null(rewritten["rules"]![0]!["reporters"]![0]!["auth"]); // The token goes to nobody else.
        Assert.Contains("http://127.0.0.1:5000/ingest/rows", serialized, StringComparison.Ordinal);
        Assert.Contains("${env:FBMCP_PORTAL_TOKEN}", serialized, StringComparison.Ordinal);
        Assert.Contains("\"path\":\"./out.ndjson\"", serialized, StringComparison.Ordinal);
        Assert.Equal("TERM-99", rewritten["terminal"]?["onMissing"]?["value"]?.GetValue<string>());
    }

    [Fact]
    public void Unavailable_reports_disabled_or_missing_binary()
    {
        using var sp = new ServiceCollection().BuildServiceProvider();
        IServiceScopeFactory scopes = sp.GetRequiredService<IServiceScopeFactory>();

        using var disabled = new PortalIngestService(
            Options.Create(new PortalIngestOptions { Enabled = false }),
            Options.Create(new SandboxOptions { Enabled = false }),
            scopes,
            NullLogger<PortalIngestService>.Instance,
            TimeProvider.System,
            Path.GetTempPath());
        Assert.Contains("disabled", disabled.Unavailable()!, StringComparison.OrdinalIgnoreCase);

        using var missingBin = new PortalIngestService(
            Options.Create(new PortalIngestOptions { Enabled = true, FbmcpWPath = "does-not-exist/fbmcp" }),
            Options.Create(new SandboxOptions()),
            scopes,
            NullLogger<PortalIngestService>.Instance,
            TimeProvider.System,
            Path.GetTempPath());
        Assert.Contains("not installed", missingBin.Unavailable()!, StringComparison.OrdinalIgnoreCase);
    }
}
