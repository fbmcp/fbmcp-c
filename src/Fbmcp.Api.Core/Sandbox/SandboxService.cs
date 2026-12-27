// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Fbmcp.Api.Core.Sandbox;

/// <summary>Settings of the workflow sandbox.</summary>
public sealed class SandboxOptions
{
    public const string Section = "Sandbox";

    /// <summary>Off until an fbmcp-w binary and its licenses are installed next to fbmcp-c.</summary>
    public bool Enabled { get; set; }

    /// <summary>The fbmcp-w executable (<c>fbmcp</c> / <c>fbmcp.exe</c>). Relative paths start at the content root.</summary>
    public string? FbmcpWPath { get; set; }

    /// <summary>The fbmcp-w instance config it reads its license and native library paths from.</summary>
    public string? InstanceConfig { get; set; }

    /// <summary>Where the private run folders go. Empty: a folder in the system's temp folder.</summary>
    public string? TempDir { get; set; }

    public long MaxUploadBytes { get; set; } = 5 * 1024 * 1024;

    /// <summary>The largest pasted text, in characters.</summary>
    public int MaxPasteChars { get; set; } = 5 * 1024 * 1024;

    public int TimeoutSeconds { get; set; } = 10;

    /// <summary>The run's process is killed above this working set.</summary>
    public int MaxMemoryMb { get; set; } = 1024;

    /// <summary>
    /// The run's process is killed when its folder holds more than this: the input plus what fbmcp-w writes (rows).
    /// A small archive can expand a lot, and fbme's output limits cannot be lowered from here.
    /// </summary>
    public int MaxDiskMb { get; set; } = 256;

    /// <summary>Lines, rows and rule rows returned in detail.</summary>
    public int MaxDetail { get; set; } = 5000;

    /// <summary>
    /// Lines (records) a run reads at most, over all files of the input; fbmcp-w stops there and says so
    /// (<c>lines.limited</c>). 0: no limit.
    /// </summary>
    public int MaxRecords { get; set; } = 50_000;

    /// <summary>The largest result fbmcp-w may write; a bigger one fails the run.</summary>
    public int MaxResultBytes { get; set; } = 64 * 1024 * 1024;

    /// <summary>Sandbox runs at the same time, over all users; more wait no longer than <see cref="QueueSeconds"/>.</summary>
    public int MaxConcurrent { get; set; } = 2;

    public int QueueSeconds { get; set; } = 5;

    /// <summary>Runs one user may start per minute.</summary>
    public int RunsPerMinute { get; set; } = 6;
}

/// <summary>How a sandbox run ended, before its result is read.</summary>
public enum SandboxOutcome
{
    Ok,
    Disabled,
    Busy,
    RateLimited,
    TooLarge,
    Timeout,
    MemoryLimit,
    DiskLimit,
    LicenseError,
    Failed,
}

/// <summary>A run's outcome, fbmcp-w's JSON result when it gave one, and a message that never holds log text.</summary>
public sealed record SandboxRun(SandboxOutcome Outcome, JsonObject? Result, string? Message, long DurationMs);

/// <summary>What the portal sends: the config, and either the pasted text or the uploaded file.</summary>
public sealed record SandboxInputData(JsonObject Workflow, string FileName, string? MachineName, Stream? File, string? Text);

/// <summary>
/// Runs <c>fbmcp sandbox</c> in a child process per run, in a private folder deleted afterwards.
/// Nothing is stored: no table row, no file after the run, no log line with input
/// text. Native crashes, hangs and memory blow-ups end one child, never the API.
/// </summary>
public sealed partial class SandboxService : IDisposable
{
    private readonly SandboxOptions _o;
    private readonly ILogger<SandboxService> _log;
    private readonly TimeProvider _time;
    private readonly string _contentRoot;
    private readonly SemaphoreSlim _slots;
    private readonly ConcurrentDictionary<string, Queue<DateTimeOffset>> _recent = new(StringComparer.Ordinal);
    private string? _version;

    public SandboxService(IOptions<SandboxOptions> options, ILogger<SandboxService> log, TimeProvider time, string contentRoot)
    {
        _o = options.Value;
        _log = log;
        _time = time;
        _contentRoot = contentRoot;
        _slots = new SemaphoreSlim(Math.Max(1, _o.MaxConcurrent));
    }

    public SandboxOptions Options => _o;

    /// <summary>The folder holding the run folders.</summary>
    public string Root => Path.GetFullPath(string.IsNullOrWhiteSpace(_o.TempDir)
        ? Path.Combine(Path.GetTempPath(), "fbmcp-c-sandbox")
        : Path.Combine(_contentRoot, _o.TempDir));

    private string? Executable => string.IsNullOrWhiteSpace(_o.FbmcpWPath) ? null : ExecutablePath(Path.GetFullPath(Path.Combine(_contentRoot, _o.FbmcpWPath)));

    /// <summary>
    /// The binary at <paramref name="path"/>; on Linux and macOS a path ending in <c>.exe</c> (the default,
    /// <c>fbmcp-w/fbmcp.exe</c>) also finds the binary without it, so one setting serves every platform.
    /// </summary>
    public static string ExecutablePath(string path)
    {
        if (OperatingSystem.IsWindows() || File.Exists(path) || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return path;
        string bare = path[..^4];
        return File.Exists(bare) ? bare : path;
    }

    /// <summary>Why the sandbox cannot run, or null when it can.</summary>
    public string? Unavailable()
    {
        if (!_o.Enabled) return "the sandbox is turned off on this server";
        if (Executable is not { } exe || !File.Exists(exe)) return "fbmcp-w is not installed next to fbmcp-c";
        return null;
    }

    /// <summary>The fbmcp-w version the sandbox runs (<c>fbmcp version</c>), or null when unknown.</summary>
    public async Task<string?> VersionAsync(CancellationToken ct)
    {
        if (_version is not null || Unavailable() is not null) return _version;
        try
        {
            // The process starts in this folder, which is missing until the first run after a restart.
            CreatePrivate(Root);
            var psi = Start(["version"]);
            using var p = Process.Start(psi)!;
            p.StandardInput.Close();
            string text = await p.StandardOutput.ReadToEndAsync(ct);
            await p.WaitForExitAsync(ct);
            string? line = text.Split('\n').FirstOrDefault(l => l.StartsWith("fbmcp-w ", StringComparison.Ordinal));
            _version = line?["fbmcp-w ".Length..].Trim();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException)
        {
            LogNoVersion(_log, ex.GetType().Name);
        }
        return _version;
    }

    /// <summary>Removes run folders a crash left behind. Called at start-up.</summary>
    public void Sweep()
    {
        if (!Directory.Exists(Root)) return;
        foreach (string dir in Directory.EnumerateDirectories(Root))
        {
            TryDelete(dir);
        }
    }

    /// <summary>False when <paramref name="user"/> started <see cref="SandboxOptions.RunsPerMinute"/> runs in the last minute.</summary>
    public bool TryTakeRate(string user)
    {
        DateTimeOffset now = _time.GetUtcNow();
        Queue<DateTimeOffset> q = _recent.GetOrAdd(user, _ => new Queue<DateTimeOffset>());
        lock (q)
        {
            while (q.Count > 0 && now - q.Peek() >= TimeSpan.FromMinutes(1)) q.Dequeue();
            if (q.Count >= Math.Max(1, _o.RunsPerMinute)) return false;
            q.Enqueue(now);
            return true;
        }
    }

    public async Task<SandboxRun> RunAsync(SandboxInputData input, CancellationToken ct)
    {
        long started = _time.GetTimestamp();
        long Took() => (long)_time.GetElapsedTime(started).TotalMilliseconds;
        if (Unavailable() is { } why) return new SandboxRun(SandboxOutcome.Disabled, null, why, 0);
        if (!await _slots.WaitAsync(TimeSpan.FromSeconds(_o.QueueSeconds), ct))
        {
            return new SandboxRun(SandboxOutcome.Busy, null, "the sandbox is busy; try again in a moment", Took());
        }
        string dir = Path.Combine(Root, Guid.NewGuid().ToString("N"));
        try
        {
            CreatePrivate(Root);
            CreatePrivate(dir);
            CreatePrivate(Path.Combine(dir, "input"));
            string name = SafeName(input.FileName, input.Text is not null);
            string path = Path.Combine(dir, "input", name);
            if (!await WriteInputAsync(input, path, ct))
            {
                return new SandboxRun(SandboxOutcome.TooLarge, null,
                    $"the input is larger than {_o.MaxUploadBytes / (1024 * 1024)} MB", Took());
            }
            return await RunProcessAsync(dir, name, input, Took, ct);
        }
        finally
        {
            TryDelete(dir);
            _slots.Release();
        }
    }

    private async Task<bool> WriteInputAsync(SandboxInputData input, string path, CancellationToken ct)
    {
        await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        if (input.Text is not null)
        {
            if (input.Text.Length > _o.MaxPasteChars) return false;
            byte[] bytes = Encoding.UTF8.GetBytes(input.Text);
            if (bytes.LongLength > _o.MaxUploadBytes) return false;
            await file.WriteAsync(bytes, ct);
            return true;
        }
        byte[] buffer = new byte[81920];
        long total = 0;
        int n;
        while ((n = await input.File!.ReadAsync(buffer, ct)) > 0)
        {
            total += n;
            if (total > _o.MaxUploadBytes) return false;
            await file.WriteAsync(buffer.AsMemory(0, n), ct);
        }
        return true;
    }

    private async Task<SandboxRun> RunProcessAsync(string dir, string name, SandboxInputData input, Func<long> took, CancellationToken ct)
    {
        ProcessStartInfo psi = Start(["sandbox", "--dir", dir, "--input", name,
            "--max-detail", _o.MaxDetail.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--max-records", Math.Max(0, _o.MaxRecords).ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(1, _o.TimeoutSeconds)));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        using var p = new Process { StartInfo = psi };
        bool memoryKilled = false;
        bool diskKilled = false;
        try
        {
            p.Start();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            LogNoStart(_log, ex.GetType().Name);
            return new SandboxRun(SandboxOutcome.Failed, null, "the sandbox could not start", took());
        }
        try
        {
            var request = new JsonObject { ["workflow"] = input.Workflow.DeepClone(), ["machineName"] = input.MachineName };
            long diskCap = (long)_o.MaxDiskMb * 1024 * 1024;
            await p.StandardInput.WriteAsync(request.ToJsonString().AsMemory(), linked.Token);
            p.StandardInput.Close();

            Task<string?> stdout = ReadCappedAsync(p.StandardOutput, _o.MaxResultBytes, linked.Token);
            Task<string?> stderr = ReadCappedAsync(p.StandardError, 8192, linked.Token);
            Task watch = Task.Run(async () =>
            {
                long cap = (long)_o.MaxMemoryMb * 1024 * 1024;
                while (!p.HasExited && !linked.IsCancellationRequested)
                {
                    try
                    {
                        p.Refresh();
                        if (p.WorkingSet64 > cap)
                        {
                            memoryKilled = true;
                            p.Kill(entireProcessTree: true);
                            return;
                        }
                        if (FolderBytes(dir) > diskCap)
                        {
                            diskKilled = true;
                            p.Kill(entireProcessTree: true);
                            return;
                        }
                    }
                    catch (InvalidOperationException)
                    {
                        return; // Exited.
                    }
                    await Task.Delay(100, CancellationToken.None);
                }
            }, CancellationToken.None);

            await p.WaitForExitAsync(linked.Token);
            string? output = await stdout;
            string? error = await stderr;
            await watch;
            if (memoryKilled)
            {
                return new SandboxRun(SandboxOutcome.MemoryLimit, null, $"the run used more than {_o.MaxMemoryMb} MB of memory", took());
            }
            if (diskKilled)
            {
                return new SandboxRun(SandboxOutcome.DiskLimit, null, $"the run wrote more than {_o.MaxDiskMb} MB", took());
            }
            if (output is null)
            {
                return new SandboxRun(SandboxOutcome.Failed, null, "the result is too large", took());
            }
            switch (p.ExitCode)
            {
                case 0:
                    return JsonNode.Parse(output) is JsonObject result
                        ? new SandboxRun(SandboxOutcome.Ok, result, null, took())
                        : new SandboxRun(SandboxOutcome.Failed, null, "the sandbox gave no result", took());
                case 4:
                    return new SandboxRun(SandboxOutcome.LicenseError, null, "the sandbox's licenses are missing or expired", took());
                default:
                    // fbmcp sandbox writes only fixed messages to stderr, never input text; still, it is not logged.
                    LogExit(_log, p.ExitCode);
                    return new SandboxRun(SandboxOutcome.Failed, null, FirstLine(error) ?? $"the sandbox failed (exit code {p.ExitCode})", took());
            }
        }
        catch (OperationCanceledException)
        {
            Kill(p);
            if (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                return new SandboxRun(SandboxOutcome.Timeout, null, $"the run took longer than {_o.TimeoutSeconds} s", took());
            }
            throw;
        }
        catch (System.Text.Json.JsonException)
        {
            return new SandboxRun(SandboxOutcome.Failed, null, "the sandbox gave an unreadable result", took());
        }
        finally
        {
            Kill(p);
        }
    }

    private ProcessStartInfo Start(IReadOnlyList<string> args)
    {
        var psi = new ProcessStartInfo(Executable!)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Root,
        };
        foreach (string a in args) psi.ArgumentList.Add(a);
        if (!string.IsNullOrWhiteSpace(_o.InstanceConfig))
        {
            psi.ArgumentList.Add("--config");
            psi.ArgumentList.Add(Path.GetFullPath(Path.Combine(_contentRoot, _o.InstanceConfig)));
        }
        // Only what the child needs: none of fbmcp-c's own settings or secrets (connection strings, keys).
        var keep = psi.Environment.Where(e => KeepVariable(e.Key)).ToList();
        psi.Environment.Clear();
        foreach (var (k, v) in keep) psi.Environment[k] = v;
        return psi;
    }

    internal static bool KeepVariable(string name) =>
        name.Equals("PATH", StringComparison.OrdinalIgnoreCase) || name.Equals("SystemRoot", StringComparison.OrdinalIgnoreCase)
        || name.Equals("windir", StringComparison.OrdinalIgnoreCase) || name.Equals("TEMP", StringComparison.OrdinalIgnoreCase)
        || name.Equals("TMP", StringComparison.OrdinalIgnoreCase) || name.Equals("TMPDIR", StringComparison.OrdinalIgnoreCase)
        || name.Equals("HOME", StringComparison.OrdinalIgnoreCase) || name.Equals("USERPROFILE", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("DOTNET_", StringComparison.OrdinalIgnoreCase)
        || (name.StartsWith("FBMCP_", StringComparison.OrdinalIgnoreCase) && name.Contains("LICENSE", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The input's file name in the run folder: the uploaded name without folders or odd characters, so
    /// <c>terminal.source: archiveName</c> sees the real name. A paste is <c>paste.log</c> unless named.
    /// </summary>
    internal static string SafeName(string? name, bool paste)
    {
        // The part after the last '/' or '\'. Not Path.GetFileName: on Windows it reads "a:" as a drive and drops it.
        string n = (name ?? "").Replace('\\', '/').Split('/').LastOrDefault() ?? "";
        var sb = new StringBuilder();
        foreach (char c in n)
        {
            sb.Append(char.IsLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_');
        }
        string clean = sb.ToString().Trim('.');
        if (clean.Length > 120) clean = clean[^120..];
        return clean.Length > 0 ? clean : paste ? "paste.log" : "upload.bin";
    }

    private static async Task<string?> ReadCappedAsync(StreamReader reader, int maxChars, CancellationToken ct)
    {
        var sb = new StringBuilder();
        char[] buffer = new char[16384];
        int n;
        bool over = false;
        while ((n = await reader.ReadAsync(buffer, ct)) > 0)
        {
            if (sb.Length + n > maxChars)
            {
                over = true;
                continue; // Drain, so the child is not blocked on a full pipe.
            }
            sb.Append(buffer, 0, n);
        }
        return over ? null : sb.ToString();
    }

    private static string? FirstLine(string? text) =>
        text?.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) is { } line
            ? (line.StartsWith("error: ", StringComparison.Ordinal) ? line[7..] : line)
            : null;

    /// <summary>The bytes under <paramref name="dir"/>; files that vanish while it counts are skipped.</summary>
    internal static long FolderBytes(string dir)
    {
        long total = 0;
        try
        {
            foreach (FileInfo f in new DirectoryInfo(dir).EnumerateFiles("*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
            }))
            {
                try
                {
                    total += OpenFileLength(f);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Deleted meanwhile.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The folder changed while it was read; the next poll counts again.
        }
        return total;
    }

    /// <summary>
    /// A file's size now. On Windows the size a folder listing gives is the directory entry's, which NTFS updates
    /// only when the writer closes the file, so a file fbmcp-w is still writing looks empty. A fresh FileInfo asks
    /// the file's own attributes, which needs no read access; an open handle is exact but fails when the writer
    /// shares nothing. The largest answer wins.
    /// </summary>
    private static long OpenFileLength(FileInfo f)
    {
        if (!OperatingSystem.IsWindows()) return f.Length;
        long size = f.Length;
        try
        {
            size = Math.Max(size, new FileInfo(f.FullName).Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Gone meanwhile; the handle below says so too.
        }
        try
        {
            using Microsoft.Win32.SafeHandles.SafeFileHandle h = File.OpenHandle(
                f.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            size = Math.Max(size, RandomAccess.GetLength(h));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The writer shares nothing: the attributes above are the best answer.
        }
        return size;
    }

    private static void Kill(Process p)
    {
        try
        {
            if (!p.HasExited) p.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // Not started or already gone.
        }
    }

    private static void CreatePrivate(string dir)
    {
        if (OperatingSystem.IsWindows())
        {
            // The service account's temp folder is private to it already.
            Directory.CreateDirectory(dir);
        }
        else
        {
            Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private void TryDelete(string dir)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A killed child may still hold a file for a moment.
                Thread.Sleep(100);
            }
        }
        LogNotDeleted(_log);
    }

    public void Dispose() => _slots.Dispose();

    // Never with input text, file names or config values.
    [LoggerMessage(Level = LogLevel.Warning, Message = "The sandbox's fbmcp-w did not report its version: {Error}")]
    private static partial void LogNoVersion(ILogger log, string error);

    [LoggerMessage(Level = LogLevel.Error, Message = "The sandbox could not start fbmcp-w: {Error}")]
    private static partial void LogNoStart(ILogger log, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A sandbox run ended with exit code {Code}")]
    private static partial void LogExit(ILogger log, int code);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A sandbox run folder could not be deleted; it is removed at the next start")]
    private static partial void LogNotDeleted(ILogger log);
}
