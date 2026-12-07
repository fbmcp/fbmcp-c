// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;

namespace Fbmcp.Api.IntegrationTests;

/// <summary>
/// The real fbmcp-w for the sandbox: FBMCPC_TEST_FBMCPW (the path of its <c>fbmcp</c>), else the package fbmcp-w's
/// scripts/package.sh staged next to this checkout (../fbmcp-w/artifacts/stage/fbmcp-w-*/fbmcp). Its licenses are
/// FBMCP_W_LICENSE, FBME_LICENSE, FBMP_LICENSE and FBMDR_LICENSE, else fbmcp-l's issued CI licenses
/// (../fbmcp-l/&lt;product&gt;/issued/fbmcp-ci.lic). CI sets FBMCPC_REQUIRE_FBMCPW=1, so a missing binary fails there.
/// </summary>
public class RealSandboxApiFactory : ApiFactory
{
    private static readonly string[] Products = ["fbmcp-w", "fbme", "fbmp", "fbmdr"];

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "fbmcpc_test_real_sandbox_" + Guid.NewGuid().ToString("N")[..12]);

    public string SandboxRoot => Path.Combine(_dir, "runs");

    /// <summary>The fbmcp to run, or null when there is none here.</summary>
    public static string? Binary { get; } = FindBinary();

    private static string? FindBinary()
    {
        if (Environment.GetEnvironmentVariable("FBMCPC_TEST_FBMCPW") is { Length: > 0 } path)
        {
            return File.Exists(path) ? Path.GetFullPath(path) : throw new FileNotFoundException("FBMCPC_TEST_FBMCPW", path);
        }
        string exe = OperatingSystem.IsWindows() ? "fbmcp.exe" : "fbmcp";
        for (string? d = AppContext.BaseDirectory; !string.IsNullOrEmpty(d); d = Path.GetDirectoryName(d))
        {
            string stage = Path.Combine(d, "fbmcp-w", "artifacts", "stage");
            if (Directory.Exists(stage))
            {
                return Directory.EnumerateDirectories(stage, "fbmcp-w-*").Order(StringComparer.Ordinal)
                    .Select(p => Path.Combine(p, exe)).LastOrDefault(File.Exists);
            }
        }
        return null;
    }

    private static string License(string product)
    {
        string env = product.ToUpperInvariant().Replace('-', '_') + "_LICENSE";
        if (Environment.GetEnvironmentVariable(env) is { Length: > 0 } token) return token.Trim();
        for (string? d = AppContext.BaseDirectory; !string.IsNullOrEmpty(d); d = Path.GetDirectoryName(d))
        {
            string file = Path.Combine(d, "fbmcp-l", product, "issued", "fbmcp-ci.lic");
            if (File.Exists(file)) return File.ReadAllText(file).Trim();
        }
        throw new InvalidOperationException($"No {product} license: set {env} or issue ../fbmcp-l/{product}/issued/fbmcp-ci.lic.");
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        if (Binary is null) return;
        string licenses = Path.Combine(_dir, "licenses");
        Directory.CreateDirectory(licenses);
        foreach (string p in Products) File.WriteAllText(Path.Combine(licenses, p + ".lic"), License(p));
        string instance = Path.Combine(_dir, "fbmcp.json");
        File.WriteAllText(instance, new JsonObject
        {
            ["instanceId"] = "fbmcpc-sandbox",
            ["license"] = new JsonObject { ["dir"] = licenses },
        }.ToJsonString());
        builder.UseSetting("Sandbox:Enabled", "true");
        builder.UseSetting("Sandbox:FbmcpWPath", Binary);
        builder.UseSetting("Sandbox:InstanceConfig", instance);
        builder.UseSetting("Sandbox:TempDir", SandboxRoot);
        builder.UseSetting("Sandbox:RunsPerMinute", "100");
        if (MaxRecords is { } max) builder.UseSetting("Sandbox:MaxRecords", max.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>The sandbox's line limit, when not the default.</summary>
    protected virtual int? MaxRecords => null;

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
        GC.SuppressFinalize(this);
    }
}

/// <summary>The sandbox endpoints running the real fbmcp-w: what the fake (FakeFbmcpW) cannot show.</summary>
public class RealSandboxTests(RealSandboxApiFactory api) : IClassFixture<RealSandboxApiFactory>
{
    private const string Log = """
        2026-12-01T10:00:01Z INFO card inserted
        2026-12-01T10:00:02Z ERROR dispense failed code=E31
        2026-12-01T10:00:03Z INFO pin ok
        2026-12-01T10:00:04Z WARN slow host
        """;

    /// <summary>Lines with time and level; kept when level is ERROR and the text says "dispense"; terminal from the name.</summary>
    private const string Config = """
        {
          "id": "atm-real", // comments are fine
          "extract": { "kind": "zip", "folder": "logs", "match": { "extensions": [ ".log" ], "recursive": true } },
          "parse": {
            "parser": "pattern",
            "settings": { "pattern": "%{ts:iso8601} %{level} %{msg}" },
            "filter": { "and": [ { "attribute": "level", "equals": "ERROR" }, { "contains": "dispense" } ] }
          },
          "report": { "attributes": [ "level", "msg" ], "reporters": [ { "type": "http", "url": "http://127.0.0.1:9/x" } ] },
          "terminal": { "source": "archiveName", "pattern": "^(?<terminal>ATM-\\d+)_" },
        }
        """;

    /// <summary>Whether the real binary is here; without it the tests pass only outside CI.</summary>
    private static bool Present()
    {
        if (RealSandboxApiFactory.Binary is not null) return true;
        Assert.False(Environment.GetEnvironmentVariable("FBMCPC_REQUIRE_FBMCPW") == "1",
            "FBMCPC_REQUIRE_FBMCPW=1 but no fbmcp-w: set FBMCPC_TEST_FBMCPW or run fbmcp-w's scripts/package.sh");
        return false;
    }

    private HttpClient Operator()
    {
        HttpClient c = api.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiFactory.PortalToken(["operator"], "real"));
        c.Timeout = TimeSpan.FromSeconds(60);
        return c;
    }

    [Fact]
    public async Task A_paste_runs_through_the_real_pipeline()
    {
        if (!Present()) return;
        using HttpClient op = Operator();

        JsonObject status = (await op.GetFromJsonAsync<JsonObject>("/api/v1/sandbox/status"))!;
        Assert.True(status["available"]!.GetValue<bool>());
        Assert.Matches(@"^\d+\.\d+\.\d+", status["engineVersion"].S());

        using var form = new MultipartFormDataContent
        {
            { new StringContent(Config), "config" },
            { new StringContent(Log), "text" },
            { new StringContent("ATM-0412_app.log"), "fileName" },
        };
        using HttpResponseMessage res = await op.PostAsync("/api/v1/sandbox/run", form);
        string text = await res.Content.ReadAsStringAsync();
        Assert.True(res.StatusCode == HttpStatusCode.OK, text);
        JsonObject r = JsonNode.Parse(text)!.AsObject();
        Assert.True(r["status"].S() == "ok", text);

        // The terminal, as the workflow's terminal section resolves it.
        JsonObject t = r["run"]!["terminals"]![0]!.AsObject();
        Assert.Equal("ATM-0412", t["terminal"].S());
        Assert.Equal("archiveName", t["source"].S());

        // Every line has a verdict; a rejected one names the condition that rejected it.
        JsonObject lines = r["lines"]!.AsObject();
        Assert.Equal(4, lines["total"]!.GetValue<long>());
        Assert.Equal(1, lines["matched"]!.GetValue<long>());
        JsonArray detail = lines["lines"]!.AsArray();
        Assert.Equal("matched", detail[1]!["verdict"].S());
        JsonObject failed = lines["conditions"]!.AsArray().Select(c => c!.AsObject())
            .Single(c => c["index"]!.GetValue<int>() == detail[0]!["failedCondition"]!.GetValue<int>());
        Assert.Equal("/parse/filter/and/0", failed["path"].S());

        // The matched row, in the report's columns; the user's http reporter never ran.
        JsonObject row = r["rows"]![0]!.AsObject();
        Assert.Equal("ATM-0412", row["terminal"].S());
        Assert.Equal("ERROR", row["level"].S());
        Assert.Equal(1, r["rowsTotal"]!.GetValue<long>());
        Assert.DoesNotContain(api.SandboxRoot, text, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(api.SandboxRoot));
    }

    [Fact]
    public async Task An_uploaded_zip_and_a_machine_name()
    {
        if (!Present()) return;
        using var zip = new MemoryStream();
        using (var a = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
        {
            using StreamWriter w = new(a.CreateEntry("logs/app.log").Open());
            await w.WriteAsync(Log);
        }
        string config = Config.Replace("""{ "source": "archiveName", "pattern": "^(?<terminal>ATM-\\d+)_" }""",
            """{ "source": "machineName" }""", StringComparison.Ordinal);
        using HttpClient op = Operator();
        using var form = new MultipartFormDataContent
        {
            { new StringContent(config), "config" },
            { new ByteArrayContent(zip.ToArray()), "file", "anything.zip" },
            { new StringContent("TERM-77"), "machineName" },
        };
        using HttpResponseMessage res = await op.PostAsync("/api/v1/sandbox/run", form);
        string text = await res.Content.ReadAsStringAsync();
        JsonObject r = JsonNode.Parse(text)!.AsObject();
        Assert.True(r["status"].S() == "ok", text);
        Assert.Equal("TERM-77", r["run"]!["terminals"]![0]!["terminal"].S());
        Assert.Equal("logs/app.log", r["run"]!["files"]![0]!["path"].S());
        Assert.Equal(1, r["lines"]!["matched"]!.GetValue<long>());
    }

    [Fact]
    public async Task A_config_error_comes_back_as_issues()
    {
        if (!Present()) return;
        using HttpClient op = Operator();
        using var form = new MultipartFormDataContent
        {
            { new StringContent("""{ "id": "atm-real", "extract": { "kind": "zip" }, "parse": { "parser": "no-such-parser" } }"""), "config" },
            { new StringContent(Log), "text" },
        };
        using HttpResponseMessage res = await op.PostAsync("/api/v1/sandbox/run", form);
        string text = await res.Content.ReadAsStringAsync();
        JsonObject r = JsonNode.Parse(text)!.AsObject();
        Assert.True(r["status"].S() == "invalid", text);
        Assert.Contains(r["issues"]!.AsArray(), i => i!["path"].S().StartsWith("parse", StringComparison.Ordinal));
    }
}

/// <summary>The real fbmcp-w with a line limit of 2.</summary>
public sealed class RealSandboxLimitFactory : RealSandboxApiFactory
{
    protected override int? MaxRecords => 2;
}

/// <summary>The line limit, as the real fbmcp-w applies it.</summary>
public class RealSandboxLimitTests(RealSandboxLimitFactory api) : IClassFixture<RealSandboxLimitFactory>
{
    [Fact]
    public async Task Only_the_first_lines_are_read_and_the_result_says_so()
    {
        if (RealSandboxApiFactory.Binary is null)
        {
            Assert.False(Environment.GetEnvironmentVariable("FBMCPC_REQUIRE_FBMCPW") == "1", "FBMCPC_REQUIRE_FBMCPW=1 but no fbmcp-w");
            return;
        }
        using HttpClient op = api.CreateClient();
        op.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiFactory.PortalToken(["operator"], "limit"));
        using var form = new MultipartFormDataContent
        {
            { new StringContent("""{ "id": "lim", "extract": { "kind": "zip" }, "parse": { "parser": "lines" } }"""), "config" },
            { new StringContent("a\nb\nc\nd\n"), "text" },
        };
        using HttpResponseMessage res = await op.PostAsync("/api/v1/sandbox/run", form);
        string text = await res.Content.ReadAsStringAsync();
        JsonObject r = JsonNode.Parse(text)!.AsObject();
        Assert.True(r["status"].S() == "ok", text);
        Assert.True(r["lines"]!["limited"]!.GetValue<bool>(), text);
        Assert.Equal(2, r["lines"]!["maxRecords"]!.GetValue<int>());
        Assert.Equal(2, r["lines"]!["total"]!.GetValue<long>());
        Assert.Equal(2, r["rowsTotal"]!.GetValue<long>());
    }
}
