// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fbmcp.Api.Core.Agents;
using Fbmcp.Api.Core.AutoReports;
using Fbmcp.Api.Core.Configs;
using Fbmcp.Api.Core.Portal;
using Fbmcp.Api.Core.Sandbox;
using Fbmcp.Api.Data;
using Fbmcp.Auth.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Fbmcp.Api.Core.Ingest;

public sealed record PortalUploadStart(string RunId, string WorkflowId, int FileCount, long TotalBytes);

public sealed record PortalUploadOutcome(
    bool Accepted,
    int StatusCode,
    string? Error,
    PortalUploadStart? Started = null);

/// <summary>
/// Streams arbitrary user-uploaded files or archives (e.g. .zip, .cab, nested archives, .xlsx, .csv, logs)
/// to an isolated per-run workspace, spawns the bundled <c>fbmcp run</c> binary with a short-lived
/// <c>FBMCP_PORTAL_TOKEN</c> env var, and cleans up credentials and temp files on exit.
/// </summary>
public sealed partial class PortalIngestService : IDisposable
{
    public const string SystemAgentId = "portal-upload";
    private const string TokenEnvVar = "FBMCP_PORTAL_TOKEN";

    private readonly PortalIngestOptions _o;
    private readonly SandboxOptions _sandbox;
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<PortalIngestService> _log;
    private readonly TimeProvider _time;
    private readonly string _contentRoot;
    private readonly SemaphoreSlim _slots;

    public PortalIngestService(
        IOptions<PortalIngestOptions> options,
        IOptions<SandboxOptions> sandbox,
        IServiceScopeFactory scopes,
        ILogger<PortalIngestService> log,
        TimeProvider time,
        string contentRoot)
    {
        _o = options.Value;
        _sandbox = sandbox.Value;
        _scopes = scopes;
        _log = log;
        _time = time;
        _contentRoot = contentRoot;
        _slots = new SemaphoreSlim(Math.Max(1, _o.MaxConcurrent));
    }

    public long MaxUploadBytes => Math.Max(1024, _o.MaxUploadBytes);
    public int MaxFiles => Math.Max(1, _o.MaxFiles);

    public string Root => Path.GetFullPath(string.IsNullOrWhiteSpace(_o.TempDir)
        ? Path.Combine(Path.GetTempPath(), "fbmcp-c-portal-ingest")
        : Path.Combine(_contentRoot, _o.TempDir));

    private string? ConfiguredFbmcpPath =>
        !string.IsNullOrWhiteSpace(_o.FbmcpWPath) ? _o.FbmcpWPath : _sandbox.FbmcpWPath;

    private string? ConfiguredInstanceConfig =>
        !string.IsNullOrWhiteSpace(_o.InstanceConfig) ? _o.InstanceConfig : _sandbox.InstanceConfig;

    private string? Executable => string.IsNullOrWhiteSpace(ConfiguredFbmcpPath)
        ? null
        : Path.GetFullPath(Path.Combine(_contentRoot, ConfiguredFbmcpPath!));

    public string? Unavailable()
    {
        bool enabled = _o.Enabled || _sandbox.Enabled;
        if (!enabled) return "portal upload is disabled on this server (enable PortalIngest:Enabled or Sandbox:Enabled)";
        if (Executable is not { } exe || !File.Exists(exe)) return "fbmcp-w binary is not installed on this server";
        return null;
    }

    public void Sweep()
    {
        if (!Directory.Exists(Root)) return;
        foreach (string dir in Directory.EnumerateDirectories(Root))
        {
            TryDelete(dir);
        }
    }

    public string AllocateRunDir(out string runId)
    {
        runId = Ids.NewUlid(_time.GetUtcNow());
        string runDir = Path.Combine(Root, runId);
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(runDir);
        Directory.CreateDirectory(Path.Combine(runDir, "input"));
        Directory.CreateDirectory(Path.Combine(runDir, "workflows"));
        Directory.CreateDirectory(Path.Combine(runDir, "work"));
        return runDir;
    }

    public static void CleanupRunDir(string? runDir) => TryDelete(runDir);

    public async Task<PortalUploadOutcome> StartRunAsync(
        string workflowId,
        string runId,
        string runDir,
        IReadOnlyList<string> inputPaths,
        long totalBytes,
        string? terminalOverride,
        string ingestBaseUrl,
        string userName,
        CancellationToken ct)
    {
        if (Unavailable() is { } why)
        {
            TryDelete(runDir);
            return new PortalUploadOutcome(false, 503, why);
        }

        if (inputPaths.Count == 0)
        {
            TryDelete(runDir);
            return new PortalUploadOutcome(false, 400, "at least one file is required");
        }

        if (!await _slots.WaitAsync(0, ct))
        {
            TryDelete(runDir);
            return new PortalUploadOutcome(false, 503, "all portal upload workers are currently busy; try again shortly");
        }

        Guid credentialId = Guid.Empty;
        bool spawned = false;
        try
        {
            DateTimeOffset now = _time.GetUtcNow();
            string rawToken;
            long revision;
            string? configHash;
            JsonObject workflowJson;

            await using (AsyncServiceScope scope = _scopes.CreateWorkerScope())
            {
                if (!LicensedScope.TryOpen(scope.ServiceProvider))
                {
                    return new PortalUploadOutcome(false, 503, "the fbmcp-c or daph license is not usable");
                }
                ConfigService configs = scope.ServiceProvider.GetRequiredService<ConfigService>();
                if (await configs.GetLatestAsync(workflowId, ct) is not { } rev)
                {
                    return new PortalUploadOutcome(false, 404, $"workflow '{workflowId}' not found");
                }
                workflowJson = rev.Config;
                revision = rev.Revision;
                configHash = rev.Hash;

                FbmcpDbContext db = scope.ServiceProvider.GetRequiredService<FbmcpDbContext>();
                Agent? agent = await db.Agents.FirstOrDefaultAsync(a => a.Id == SystemAgentId, ct);
                if (agent is null)
                {
                    db.Agents.Add(new Agent
                    {
                        Id = SystemAgentId,
                        DisplayName = "Portal Upload Runner",
                        CreatedAt = now,
                        CreatedBy = "system",
                        Disabled = false,
                    });
                    await db.SaveChangesAsync(ct);
                }
                else if (agent.Disabled)
                {
                    agent.Disabled = false;
                    await db.SaveChangesAsync(ct);
                }
                // Like every agent it may send rows of its own workflows only. One statement, as uploads run at the same time.
                await db.Database.ExecuteSqlAsync(
                    $"UPDATE agents SET workflows = array_append(workflows, {workflowId}) WHERE id = {SystemAgentId} AND NOT {workflowId} = ANY(workflows)", ct);

                CredentialService creds = scope.ServiceProvider.GetRequiredService<CredentialService>();
                TimeSpan lifetime = TimeSpan.FromSeconds(Math.Max(60, _o.TimeoutSeconds + 300));
                if (await creds.CreateAsync(SystemAgentId, $"portal-upload-{runId}", now + lifetime, userName, ct) is not { } created)
                {
                    return new PortalUploadOutcome(false, 500, "failed to issue short-lived upload credential");
                }
                credentialId = created.Credential.Id;
                rawToken = created.Token;

                db.Runs.Add(new Run
                {
                    RunId = runId,
                    Origin = RunOrigins.Local,
                    AgentId = SystemAgentId,
                    WorkflowId = workflowId,
                    Revision = revision,
                    ConfigHash = configHash,
                    Status = RunStatus.Running,
                    CreatedAt = now,
                });
                await db.SaveChangesAsync(ct);
            }

            JsonObject rewrittenWorkflow = RewriteWorkflowForPortal(workflowJson, ingestBaseUrl, terminalOverride);
            rewrittenWorkflow["id"] = workflowId;
            string workflowsDir = Path.Combine(runDir, "workflows");
            string workDir = Path.Combine(runDir, "work");
            string workflowPath = Path.Combine(workflowsDir, workflowId + ".json");
            // nosemgrep: csharp.lang.security.filesystem.unsafe-path-combine.unsafe-path-combine -- a folder this service made; the name is a checked workflow id
            await File.WriteAllTextAsync(workflowPath, rewrittenWorkflow.ToJsonString(), Encoding.UTF8, ct);

            string? baseInstanceConfig = string.IsNullOrWhiteSpace(ConfiguredInstanceConfig)
                ? null
                : Path.GetFullPath(Path.Combine(_contentRoot, ConfiguredInstanceConfig!));
            JsonObject instanceConfig = BuildInstanceConfig(baseInstanceConfig, workflowsDir, workDir, Path.Combine(runDir, "input"));
            string instancePath = Path.Combine(runDir, "fbmcp.json");
            // nosemgrep: csharp.lang.security.filesystem.unsafe-path-combine.unsafe-path-combine -- a folder this service made; the name is a checked workflow id
            await File.WriteAllTextAsync(instancePath, instanceConfig.ToJsonString(), Encoding.UTF8, ct);

            var psi = new ProcessStartInfo(Executable!)
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = runDir,
            };
            psi.ArgumentList.Add("run");
            psi.ArgumentList.Add("--config");
            psi.ArgumentList.Add(instancePath);
            psi.ArgumentList.Add("--workflow");
            psi.ArgumentList.Add(workflowId);
            psi.ArgumentList.Add("--run-id");
            psi.ArgumentList.Add(runId);
            foreach (string inputPath in inputPaths)
            {
                psi.ArgumentList.Add("--archive");
                psi.ArgumentList.Add(inputPath);
            }

            var keep = psi.Environment.Where(e => SandboxService.KeepVariable(e.Key)).ToList();
            psi.Environment.Clear();
            foreach (var (k, v) in keep) psi.Environment[k] = v;
            psi.Environment[TokenEnvVar] = rawToken;

            Process? process = Process.Start(psi);
            if (process is null)
            {
                await MarkRunFailedAsync(runId, "failed to launch fbmcp-w process");
                return new PortalUploadOutcome(false, 500, "failed to start fbmcp-w worker");
            }
            process.StandardInput.Close();

            spawned = true;
            _ = MonitorChildAsync(process, runId, workflowId, runDir, credentialId);
            return new PortalUploadOutcome(true, 202, null, new PortalUploadStart(runId, workflowId, inputPaths.Count, totalBytes));
        }
        finally
        {
            if (!spawned)
            {
                if (credentialId != Guid.Empty)
                {
                    await RevokeCredentialSafeAsync(credentialId);
                }
                TryDelete(runDir);
                _slots.Release();
            }
        }
    }

    private async Task MonitorChildAsync(Process process, string runId, string workflowId, string runDir, Guid credentialId)
    {
        try
        {
            Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
            Task<string> stderrTask = process.StandardError.ReadToEndAsync();

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(30, _o.TimeoutSeconds)));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                await MarkRunFailedAsync(runId, $"portal upload run timed out after {_o.TimeoutSeconds}s");
                LogWorkerFailed(_log, workflowId, runId, -1, "timeout");
                return;
            }

            string stderr = await stderrTask;
            _ = await stdoutTask;

            if (process.ExitCode != 0)
            {
                string summary = FirstLine(stderr) ?? $"exit code {process.ExitCode.ToString(CultureInfo.InvariantCulture)}";
                await MarkRunFailedAsync(runId, summary);
                LogWorkerFailed(_log, workflowId, runId, process.ExitCode, summary);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogWorkerFailed(_log, workflowId, runId, -1, ex.Message);
            await MarkRunFailedAsync(runId, ex.Message);
        }
        finally
        {
            process.Dispose();
            await RevokeCredentialSafeAsync(credentialId);
            TryDelete(runDir);
            _slots.Release();
        }
    }

    private async Task RevokeCredentialSafeAsync(Guid credentialId)
    {
        try
        {
            await using AsyncServiceScope scope = _scopes.CreateWorkerScope();
            await scope.ServiceProvider.GetRequiredService<CredentialService>().RevokeAsync(credentialId, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogCleanupError(_log, ex.Message);
        }
    }

    private async Task MarkRunFailedAsync(string runId, string error)
    {
        try
        {
            await using AsyncServiceScope scope = _scopes.CreateWorkerScope();
            FbmcpDbContext db = scope.ServiceProvider.GetRequiredService<FbmcpDbContext>();
            DateTimeOffset now = _time.GetUtcNow();
            var resultJson = new JsonObject { ["status"] = "failed", ["error"] = error }.ToJsonString();
            await db.Runs
                .Where(r => r.RunId == runId && r.Status == RunStatus.Running)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(r => r.Status, "failed")
                    .SetProperty(r => r.FinishedAt, now)
                    .SetProperty(r => r.Result, resultJson), CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogCleanupError(_log, ex.Message);
        }
    }

    /// <summary>Sanitizes a user-supplied filename and guarantees uniqueness within one upload batch.</summary>
    internal static string SafeUploadName(string? fileName, HashSet<string> used)
    {
        ArgumentNullException.ThrowIfNull(used);
        string safe = SandboxService.SafeName(fileName, paste: false);
        if (used.Add(safe)) return safe;

        string stem = Path.GetFileNameWithoutExtension(safe);
        string ext = Path.GetExtension(safe);
        for (int i = 2; i < 10_000; i++)
        {
            string suffix = "_" + i.ToString(CultureInfo.InvariantCulture);
            int maxStem = Math.Max(1, 120 - ext.Length - suffix.Length);
            string trimmedStem = stem.Length > maxStem ? stem[..maxStem] : stem;
            string candidate = trimmedStem + suffix + ext;
            if (used.Add(candidate)) return candidate;
        }
        return Guid.NewGuid().ToString("N")[..12] + ext;
    }

    /// <summary>
    /// Clones <paramref name="workflowConfig"/>, points its HTTP reporter at <paramref name="ingestBaseUrl"/>/ingest/rows
    /// using <c>${env:FBMCP_PORTAL_TOKEN}</c> (never a literal token), and optionally overrides terminal resolution.
    /// </summary>
    internal static JsonObject RewriteWorkflowForPortal(
        JsonObject workflowConfig,
        string ingestBaseUrl,
        string? terminalOverride)
    {
        ArgumentNullException.ThrowIfNull(workflowConfig);
        ArgumentException.ThrowIfNullOrWhiteSpace(ingestBaseUrl);

        var clone = (JsonObject)workflowConfig.DeepClone();
        string baseUrl = ingestBaseUrl.TrimEnd('/');
        string rowsUrl = baseUrl + "/ingest/rows";
        // Summaries, categories, measures and rules go the same way as the rows, with the same short-lived token.
        SendWithToken(clone, baseUrl);

        var report = clone["report"] as JsonObject ?? new JsonObject();
        clone["report"] = report;

        var reporters = report["reporters"] as JsonArray ?? new JsonArray();
        report["reporters"] = reporters;

        for (int i = reporters.Count - 1; i >= 0; i--)
        {
            if (reporters[i] is JsonObject r
                && (string?)r["type"] == "http"
                && (string?)r["url"] is { } url
                && Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
                && uri.AbsolutePath.TrimEnd('/').EndsWith("/ingest/rows", StringComparison.OrdinalIgnoreCase))
            {
                reporters.RemoveAt(i);
            }
        }

        reporters.Add(new JsonObject
        {
            ["type"] = "http",
            ["url"] = rowsUrl,
            ["auth"] = TokenAuth(),
        });

        if (!string.IsNullOrWhiteSpace(terminalOverride))
        {
            clone["terminal"] = new JsonObject
            {
                ["source"] = "archiveName",
                ["pattern"] = "^(?!x)x$",
                ["onMissing"] = new JsonObject
                {
                    ["action"] = "value",
                    ["value"] = terminalOverride.Trim(),
                },
            };
        }

        return clone;
    }

    private static JsonObject TokenAuth() => new() { ["type"] = "bearer", ["token"] = $"${{env:{TokenEnvVar}}}" };

    /// <summary>Points every reporter that sends to an /ingest address of fbmcp-c at this service, with the upload's token.</summary>
    private static void SendWithToken(JsonNode? node, string baseUrl)
    {
        if (node is JsonArray items)
        {
            foreach (JsonNode? item in items) SendWithToken(item, baseUrl);
        }
        if (node is not JsonObject o) return;
        if (o["type"] is JsonValue type && type.TryGetValue(out string? kind) && kind == "http"
            && o["url"] is JsonValue address && address.TryGetValue(out string? url)
            && Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
            && uri.AbsolutePath.LastIndexOf("/ingest/", StringComparison.OrdinalIgnoreCase) is >= 0 and int at)
        {
            o["url"] = baseUrl + uri.AbsolutePath[at..];
            o["auth"] = TokenAuth();
            return;
        }
        foreach (KeyValuePair<string, JsonNode?> child in o) SendWithToken(child.Value, baseUrl);
    }

    /// <summary>Creates an isolated instance config pointing at the temporary workflows/work/input directories.</summary>
    internal static JsonObject BuildInstanceConfig(
        string? baseInstanceConfigPath,
        string workflowsDir,
        string workDir,
        string inputDir)
    {
        JsonObject? baseCfg = null;
        string? baseDir = null;
        if (!string.IsNullOrWhiteSpace(baseInstanceConfigPath) && File.Exists(baseInstanceConfigPath))
        {
            baseDir = Path.GetDirectoryName(Path.GetFullPath(baseInstanceConfigPath));
            baseCfg = JsonNode.Parse(File.ReadAllText(baseInstanceConfigPath)) as JsonObject;
        }

        var runtime = new JsonObject
        {
            ["workDir"] = workDir,
            ["allowedInputRoots"] = new JsonArray { inputDir },
            ["allowedEnv"] = new JsonArray { TokenEnvVar },
        };

        var audit = new JsonObject
        {
            ["dir"] = Path.Combine(workDir, "audit"),
            ["allowUnsigned"] = true,
        };
        if (baseCfg?["audit"] is JsonObject baseAudit && baseAudit["hmacKey"] is JsonNode hmac)
        {
            audit["hmacKey"] = hmac.DeepClone();
            audit["allowUnsigned"] = baseAudit["allowUnsigned"]?.DeepClone() ?? JsonValue.Create(false);
        }

        var cfg = new JsonObject
        {
            ["schemaVersion"] = 1,
            ["instanceId"] = SystemAgentId,
            ["workflowsDir"] = workflowsDir,
            ["runtime"] = runtime,
            ["audit"] = audit,
            ["backup"] = new JsonObject
            {
                ["dir"] = Path.Combine(workDir, "backup"),
                ["mode"] = "copy",
            },
        };

        if (baseCfg?["license"] is JsonObject baseLic)
        {
            var lic = new JsonObject();
            foreach (string key in new[] { "dir", "path", "fbmePath", "fbmpPath", "fbmdrPath" })
            {
                if (baseLic[key]?.GetValue<string?>() is { Length: > 0 } p)
                {
                    lic[key] = ResolveMaybeRelative(baseDir, p);
                }
            }
            cfg["license"] = lic;
        }

        if (baseCfg?["native"] is JsonObject baseNative)
        {
            var native = new JsonObject();
            foreach (string key in new[] { "fbme", "fbmp", "fbmdr" })
            {
                if (baseNative[key]?.GetValue<string?>() is { Length: > 0 } p)
                {
                    native[key] = ResolveMaybeRelative(baseDir, p);
                }
            }
            if (baseNative["checkVersions"] is JsonNode cv) native["checkVersions"] = cv.DeepClone();
            cfg["native"] = native;
        }

        return cfg;
    }

    private static string ResolveMaybeRelative(string? baseDir, string path) =>
        string.IsNullOrEmpty(baseDir) || Path.IsPathRooted(path)
            ? path
            : Path.GetFullPath(Path.Combine(baseDir, path));

    private static string? FirstLine(string? text) =>
        text?.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);

    private static void TryDelete(string? dir)
    {
        if (string.IsNullOrEmpty(dir)) return;
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
    }

    public void Dispose() => _slots.Dispose();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Portal ingest worker failed for workflow {WorkflowId} run {RunId} (exit {ExitCode}): {Reason}")]
    private static partial void LogWorkerFailed(ILogger logger, string workflowId, string runId, int exitCode, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Portal ingest cleanup error: {Reason}")]
    private static partial void LogCleanupError(ILogger logger, string reason);
}
