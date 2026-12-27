// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Fbmcp.Api.Core.Sandbox;
using Fbmcp.Api.Data;
using System.Collections.Concurrent;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Fbmcp.Api.IntegrationTests;

/// <summary>The API with the sandbox turned on, running the fake fbmcp-w (tests/FakeFbmcpW) in its own temp folder.</summary>
public sealed class SandboxApiFactory : ApiFactory
{
    public string SandboxRoot { get; } = Path.Combine(Path.GetTempPath(), "fbmcpc_test_sandbox_" + Guid.NewGuid().ToString("N")[..12]);

    /// <summary>Every log message the host wrote, at every level, to check that none holds input.</summary>
    public ConcurrentQueue<string> Logs { get; } = new();

    public static string FakeFbmcpW => Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "fbmcp.exe" : "fbmcp");

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Sandbox:Enabled", "true");
        builder.UseSetting("Sandbox:FbmcpWPath", FakeFbmcpW);
        builder.UseSetting("Sandbox:InstanceConfig", Path.Combine(AppContext.BaseDirectory, "sandbox-instance.json"));
        builder.UseSetting("Sandbox:TempDir", SandboxRoot);
        builder.UseSetting("Sandbox:RunsPerMinute", "3");
        builder.UseSetting("Sandbox:MaxUploadBytes", "4096");
        builder.ConfigureLogging(l => l.SetMinimumLevel(LogLevel.Trace).AddProvider(new CapturingLogs(Logs)));
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        if (Directory.Exists(SandboxRoot))
        {
            Directory.Delete(SandboxRoot, recursive: true);
        }
        GC.SuppressFinalize(this);
    }
}

internal sealed class CapturingLogs(ConcurrentQueue<string> into) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new Logger(into, categoryName);

    public void Dispose()
    {
    }

    private sealed class Logger(ConcurrentQueue<string> into, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            into.Enqueue($"{category} {formatter(state, exception)} {exception}");
            if (state is IEnumerable<KeyValuePair<string, object?>> values)
            {
                foreach (KeyValuePair<string, object?> v in values) into.Enqueue($"{category} {v.Key}={v.Value}");
            }
        }
    }
}

public class SandboxTests(SandboxApiFactory api) : IClassFixture<SandboxApiFactory>
{
    private HttpClient As(string user, params string[] roles)
    {
        HttpClient c = api.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiFactory.PortalToken(roles, user));
        return c;
    }

    private static MultipartFormDataContent Paste(string workflowId, string text, string? machineName = null, string? fileName = null)
    {
        var form = new MultipartFormDataContent
        {
            // Comments and trailing commas are fine, as in the config editor.
            { new StringContent("{ \"id\": \"" + workflowId + "\", // a comment\n \"parse\": {}, }"), "config" },
            { new StringContent(text), "text" },
        };
        if (machineName is not null) form.Add(new StringContent(machineName), "machineName");
        if (fileName is not null) form.Add(new StringContent(fileName), "fileName");
        return form;
    }

    private static MultipartFormDataContent Upload(string workflowId, byte[] bytes, string fileName) => new()
    {
        { new StringContent($$"""{ "id": "{{workflowId}}" }"""), "config" },
        { new ByteArrayContent(bytes), "file", fileName },
    };

    private static async Task<Dictionary<string, int>> CountRows(FbmcpDbContext db) => new()
    {
        ["workflows"] = await db.Workflows.CountAsync(),
        ["revisions"] = await db.WorkflowRevisions.CountAsync(),
        ["agents"] = await db.Agents.CountAsync(),
        ["work"] = await db.WorkItems.CountAsync(),
        ["runs"] = await db.Runs.CountAsync(),
        ["events"] = await db.RunEvents.CountAsync(),
        ["summaries"] = await db.RunSummaries.CountAsync(),
        ["categories"] = await db.RunCategories.CountAsync(),
        ["ruleSummaries"] = await db.RunRuleSummaries.CountAsync(),
        ["ingest"] = await db.IngestRequests.CountAsync(),
        ["audit"] = await db.AuditEntries.CountAsync(),
        ["usage"] = await db.UsageEvents.CountAsync(),
        ["dashboards"] = await db.Dashboards.CountAsync(),
        ["actions"] = await db.PortalActions.CountAsync(),
    };

    [Fact]
    public async Task Status_reports_the_engine_and_the_limits()
    {
        using HttpClient op = As("sam", "operator");
        JsonObject status = (await op.GetFromJsonAsync<JsonObject>("/api/v1/sandbox/status"))!;
        Assert.True(status["available"]!.GetValue<bool>());
        Assert.Equal("0.0.0-fake", status["engineVersion"].S());
        Assert.Equal(4096, status["maxUploadBytes"]!.GetValue<long>());
        Assert.NotNull(status["agentVersions"]);

        using HttpClient viewer = As("vic", "viewer");
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/v1/sandbox/status")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsync("/api/v1/sandbox/run", Paste("wf", "a"))).StatusCode);
    }

    [Fact]
    public async Task A_run_returns_the_result_and_leaves_nothing_but_the_action_log_row()
    {
        const string Marker = "SECRET-LINE-7f3a";
        Environment.SetEnvironmentVariable("FBMCPC_SANDBOX_TEST_TOKEN", "do-not-pass");
        try
        {
            Dictionary<string, int> before = await api.WithDb(CountRows);
            using HttpClient op = As("ola", "operator");
            using HttpResponseMessage res = await op.PostAsync("/api/v1/sandbox/run",
                Paste("wf-paste", $"first\n{Marker}\nthird\n", machineName: "TERM-42", fileName: "../../etc/odd name.log"));
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            JsonObject body = (await res.Content.ReadFromJsonAsync<JsonObject>())!;

            Assert.Equal("ok", body["status"].S());
            Assert.Equal("0.0.0-fake", body["engineVersion"].S());
            Assert.Equal(3, body["lines"]!["total"]!.GetValue<long>());
            Assert.Equal(Marker, body["lines"]!["lines"]![1]!["text"].S());
            JsonObject terminal = body["run"]!["terminals"]![0]!.AsObject();
            Assert.Equal("TERM-42", terminal["terminal"].S());
            Assert.Equal("odd_name.log", terminal["archive"].S()); // Folders and odd characters are gone.
            Assert.Equal(1, body["rowsTotal"]!.GetValue<long>());

            // The child sees none of the server's variables, and gets the instance config and the detail cap.
            string[] warnings = body["run"]!["warnings"]!.AsArray().Select(w => w.S()).ToArray();
            Assert.DoesNotContain(warnings, w => w.StartsWith("env:", StringComparison.Ordinal));
            Assert.Contains("config:sandbox-instance.json", warnings);
            Assert.Contains("maxDetail:5000", warnings);
            Assert.Contains("maxRecords:50000", warnings);

            // Nothing stored but one action log row, which holds no input text.
            Dictionary<string, int> after = await api.WithDb(CountRows);
            Assert.Equal(before["actions"] + 1, after["actions"]);
            Assert.All(before.Keys.Where(k => k != "actions"), k => Assert.Equal(before[k], after[k]));
            var row = await api.WithDb(db => db.PortalActions.Where(a => a.Action == "sandbox.run" && a.TargetId == "wf-paste").SingleAsync());
            Assert.Equal("user-ola", row.UserId);
            Assert.DoesNotContain(Marker, row.Data!, StringComparison.Ordinal);
            Assert.DoesNotContain("odd", row.Data!, StringComparison.Ordinal);
            JsonObject data = (JsonObject)JsonNode.Parse(row.Data!)!;
            Assert.Equal("Ok", data["outcome"].S());
            Assert.Equal(Encoding.UTF8.GetByteCount($"first\n{Marker}\nthird\n"), data["bytes"]!.GetValue<long>());

            // And no file survives the run.
            Assert.Empty(Directory.EnumerateFileSystemEntries(api.SandboxRoot));
        }
        finally
        {
            Environment.SetEnvironmentVariable("FBMCPC_SANDBOX_TEST_TOKEN", null);
        }
    }

    [Fact]
    public async Task No_log_line_holds_the_input_or_its_name()
    {
        const string Marker = "LOGGED-SECRET-91c2";
        using HttpClient op = As("lou", "operator");
        Assert.Equal(HttpStatusCode.OK, (await op.PostAsync("/api/v1/sandbox/run",
            Paste("wf-log", Marker + "\n", fileName: "zz-hidden-name.log"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await op.PostAsync("/api/v1/sandbox/run", Paste("crash", Marker))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await op.PostAsync("/api/v1/sandbox/run",
            Upload("crash", Encoding.UTF8.GetBytes(Marker), "zz-hidden-name.zip"))).StatusCode);
        Assert.NotEmpty(api.Logs);
        Assert.DoesNotContain(api.Logs, l => l.Contains(Marker, StringComparison.Ordinal));
        Assert.DoesNotContain(api.Logs, l => l.Contains("zz-hidden-name", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_upload_keeps_its_name_for_the_terminal()
    {
        using HttpClient op = As("uma", "operator");
        using HttpResponseMessage res = await op.PostAsync("/api/v1/sandbox/run", Upload("wf-up", "a\nb\n"u8.ToArray(), "TERM-9_logs.txt"));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        JsonObject body = (await res.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal("T-TERM-9_logs.txt", body["run"]!["terminals"]![0]!["terminal"].S());
        Assert.Equal("archiveName", body["run"]!["terminals"]![0]!["source"].S());
        Assert.Equal(4, body["run"]!["files"]![0]!["size"]!.GetValue<long>());
    }

    [Fact]
    public async Task Bad_requests_are_refused_before_anything_runs()
    {
        using HttpClient op = As("bea", "operator");
        var notJson = new MultipartFormDataContent { { new StringContent("not json"), "config" }, { new StringContent("x"), "text" } };
        Assert.Equal(HttpStatusCode.BadRequest, (await op.PostAsync("/api/v1/sandbox/run", notJson)).StatusCode);
        var noInput = new MultipartFormDataContent { { new StringContent("{}"), "config" } };
        Assert.Equal(HttpStatusCode.BadRequest, (await op.PostAsync("/api/v1/sandbox/run", noInput)).StatusCode);
        MultipartFormDataContent both = Upload("wf", "a"u8.ToArray(), "a.log");
        both.Add(new StringContent("b"), "text");
        Assert.Equal(HttpStatusCode.BadRequest, (await op.PostAsync("/api/v1/sandbox/run", both)).StatusCode);

        using HttpResponseMessage big = await op.PostAsync("/api/v1/sandbox/run", Upload("wf-big", new byte[5000], "big.log"));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, big.StatusCode);
        using HttpResponseMessage bigPaste = await op.PostAsync("/api/v1/sandbox/run", Paste("wf-big", new string('x', 5000)));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, bigPaste.StatusCode);
        Assert.Empty(Directory.EnumerateFileSystemEntries(api.SandboxRoot));
    }

    [Fact]
    public async Task Each_user_gets_a_few_runs_a_minute()
    {
        using HttpClient op = As("rae", "operator");
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await op.PostAsync("/api/v1/sandbox/run", Paste("wf-rate", "a"))).StatusCode);
        }
        Assert.Equal(HttpStatusCode.TooManyRequests, (await op.PostAsync("/api/v1/sandbox/run", Paste("wf-rate", "a"))).StatusCode);
        using HttpClient other = As("roy", "operator");
        Assert.Equal(HttpStatusCode.OK, (await other.PostAsync("/api/v1/sandbox/run", Paste("wf-rate", "a"))).StatusCode);
    }

    [Fact]
    public async Task Engine_failures_say_what_stopped_the_run()
    {
        using HttpClient op = As("fay", "operator");
        using HttpResponseMessage crash = await op.PostAsync("/api/v1/sandbox/run", Paste("crash", "a"));
        Assert.Equal(HttpStatusCode.OK, crash.StatusCode);
        JsonObject body = (await crash.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal("failed", body["status"].S());
        Assert.Equal("something broke", body["message"].S());

        using HttpResponseMessage license = await op.PostAsync("/api/v1/sandbox/run", Paste("license", "a"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, license.StatusCode);
        Assert.Empty(Directory.EnumerateFileSystemEntries(api.SandboxRoot));
    }
}

public class SandboxOffTests(ApiFactory api) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task A_server_without_the_sandbox_says_why()
    {
        using HttpClient op = api.PortalClient("operator");
        JsonObject status = (await op.GetFromJsonAsync<JsonObject>("/api/v1/sandbox/status"))!;
        Assert.False(status["available"]!.GetValue<bool>());
        Assert.Contains("turned off", status["reason"].S(), StringComparison.Ordinal);
        var form = new MultipartFormDataContent { { new StringContent("{}"), "config" }, { new StringContent("a"), "text" } };
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await op.PostAsync("/api/v1/sandbox/run", form)).StatusCode);
    }
}

/// <summary>
/// fbmcp-c reads what the real fbmcp-w writes. TestData/sandbox/result.json comes from fbmcp-w's
/// SandboxTests.The_result_json_has_every_section (FBMCPW_SANDBOX_SAMPLE=&lt;file&gt;); refresh it when fbmcp-w's result changes.
/// </summary>
public class SandboxResultContractTests
{
    private static JsonObject Sample() =>
        (JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestData", "sandbox", "result.json")))!;

    [Fact]
    public void Every_section_of_a_real_result_is_read()
    {
        Fbmcp.Api.Operator.SandboxRunResponse r = Fbmcp.Api.Operator.SandboxEndpoints.ReadResult(Sample())!;
        Assert.Equal("ok", r.Status);
        Assert.NotNull(r.ConfigHash);
        Assert.True(r.Run!.Files[0].RecordsSeen > 0);
        Assert.False(string.IsNullOrEmpty(r.Run.Files[0].ExtractStatus));
        Assert.False(string.IsNullOrEmpty(r.Run.Archives[0].Path));
        Assert.False(string.IsNullOrEmpty(r.Run.Terminals[0].Source));
        Assert.NotEmpty(r.Run.Summary[0].Group);
        Assert.NotNull(r.Run.Summary[0].FirstTs);
        Assert.False(string.IsNullOrEmpty(r.Run.Categories[0].Value));
        Assert.True(r.Run.Rules!.Rules[0].Instances > 0);
        Assert.False(string.IsNullOrEmpty(r.Run.Rules.Summary[0].Outcome));
        Assert.True(r.Lines!.Total > 0);
        Assert.NotEmpty(r.Lines.Conditions);
        Assert.Contains(r.Lines.Lines, l => l.FailedCondition is not null && l.Verdict != "matched");
        Assert.NotEmpty(r.Rows);
        Assert.True(r.RuleRowsTotal > 0);
        Assert.NotEqual(default, r.Events[0].Time);
        Assert.False(string.IsNullOrEmpty(r.Events[0].Type));
    }

    [Fact]
    public void A_result_that_does_not_fit_is_not_a_crash()
    {
        JsonObject bad = Sample();
        bad["lines"]!["total"] = "many";
        Assert.Null(Fbmcp.Api.Operator.SandboxEndpoints.ReadResult(bad));
    }
}

/// <summary>The service's limits, with settings the shared host does not use.</summary>
public sealed class SandboxServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fbmcpc_test_sandbox_" + Guid.NewGuid().ToString("N")[..12]);

    private SandboxService Service(Action<SandboxOptions>? tune = null)
    {
        var o = new SandboxOptions { Enabled = true, FbmcpWPath = SandboxApiFactory.FakeFbmcpW, TempDir = _root, TimeoutSeconds = 2 };
        tune?.Invoke(o);
        return new SandboxService(Options.Create(o), NullLogger<SandboxService>.Instance, TimeProvider.System, AppContext.BaseDirectory);
    }

    private static SandboxInputData Input(string id, string text = "a\n") =>
        new(new JsonObject { ["id"] = id }, "x.log", null, null, text);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task The_version_is_known_before_the_first_run()
    {
        using SandboxService s = Service();
        Assert.False(Directory.Exists(_root));
        Assert.Equal("0.0.0-fake", await s.VersionAsync(default));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(_root));
        }
    }

    [Fact]
    public async Task A_run_that_takes_too_long_is_killed_and_cleaned_up()
    {
        using SandboxService s = Service();
        SandboxRun run = await s.RunAsync(Input("sleep"), default);
        Assert.Equal(SandboxOutcome.Timeout, run.Outcome);
        Assert.InRange(run.DurationMs, 1500, 15000);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_root));
    }

    [Fact]
    public async Task A_result_over_the_cap_is_dropped()
    {
        using SandboxService s = Service(o => o.MaxResultBytes = 1024 * 1024);
        SandboxRun run = await s.RunAsync(Input("flood"), default);
        Assert.Equal(SandboxOutcome.Failed, run.Outcome);
        Assert.Contains("too large", run.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_run_that_fills_its_folder_is_killed_and_cleaned_up()
    {
        using SandboxService s = Service(o => { o.MaxDiskMb = 8; o.TimeoutSeconds = 30; });
        SandboxRun run = await s.RunAsync(Input("disk"), default);
        Assert.Equal(SandboxOutcome.DiskLimit, run.Outcome);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_root));
    }

    [Fact]
    public async Task Runs_beyond_the_concurrency_limit_wait_then_give_up()
    {
        using SandboxService s = Service(o => { o.MaxConcurrent = 1; o.QueueSeconds = 0; });
        Task<SandboxRun> first = s.RunAsync(Input("sleep"), default);
        await Task.Delay(300);
        SandboxRun second = await s.RunAsync(Input("ok"), default);
        Assert.Equal(SandboxOutcome.Busy, second.Outcome);
        Assert.Equal(SandboxOutcome.Timeout, (await first).Outcome);
    }

    [Fact]
    public async Task Sweep_removes_what_a_crash_left()
    {
        using SandboxService s = Service();
        string left = Path.Combine(_root, "abc");
        Directory.CreateDirectory(Path.Combine(left, "input"));
        await File.WriteAllTextAsync(Path.Combine(left, "input", "a.log"), "secret");
        s.Sweep();
        Assert.Empty(Directory.EnumerateFileSystemEntries(_root));
    }

    [Fact]
    public void Rate_limit_frees_up_after_a_minute()
    {
        var time = new ShiftedTime();
        var o = new SandboxOptions { RunsPerMinute = 2 };
        using var s = new SandboxService(Options.Create(o), NullLogger<SandboxService>.Instance, time, AppContext.BaseDirectory);
        Assert.True(s.TryTakeRate("u"));
        Assert.True(s.TryTakeRate("u"));
        Assert.False(s.TryTakeRate("u"));
        Assert.True(s.TryTakeRate("v"));
        time.Offset = TimeSpan.FromSeconds(61);
        Assert.True(s.TryTakeRate("u"));
    }
}
