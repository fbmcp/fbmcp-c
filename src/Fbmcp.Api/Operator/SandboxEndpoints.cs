// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Fbmcp.Api.Auth;
using Fbmcp.Api.Core.Portal;
using Fbmcp.Api.Core.Sandbox;
using Fbmcp.Api.Data;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.Operator;

/// <summary>
/// The workflow sandbox (docs/features/sandbox.md): run a config on one upload or paste through fbmcp-w's real
/// pipeline, and store nothing. The one row written is the action log entry, without any input text.
/// </summary>
internal static class SandboxEndpoints
{
    /// <summary>The request body limit: the upload cap plus the config and the form's overhead.</summary>
    private const long MaxRequestBytes = 8L * 1024 * 1024;

    public static void Map(RouteGroupBuilder api)
    {
        RouteGroupBuilder sb = api.MapGroup("/sandbox").WithTags("Sandbox");
        sb.MapGet("/status", Status).WithName("getSandboxStatus").RequireAuthorization(Policies.Operator);
        sb.MapPost("/run", Run).WithName("runSandbox")
            .DisableAntiforgery()
            .Accepts<SandboxRunForm>("multipart/form-data")
            .WithMetadata(new RequestSizeLimitAttribute(MaxRequestBytes))
            .WithMetadata(new RequestFormLimitsAttribute { MultipartBodyLengthLimit = MaxRequestBytes })
            .Produces(StatusCodes.Status413PayloadTooLarge)
            .Produces(StatusCodes.Status429TooManyRequests)
            .Produces(StatusCodes.Status503ServiceUnavailable)
            .RequireAuthorization(Policies.Operator);
    }

    private static async Task<Ok<SandboxStatusDto>> Status(SandboxService sandbox, FbmcpDbContext db, CancellationToken ct)
    {
        string? why = sandbox.Unavailable();
        string? version = why is null ? await sandbox.VersionAsync(ct) : null;
        List<string> agents = await db.Agents.AsNoTracking().Where(a => !a.Disabled && a.FbmcpVersion != null)
            .Select(a => a.FbmcpVersion!).Distinct().OrderBy(v => v).ToListAsync(ct);
        SandboxOptions o = sandbox.Options;
        return TypedResults.Ok(new SandboxStatusDto(why is null, why, version, agents, o.MaxUploadBytes, o.TimeoutSeconds, o.MaxDetail, o.MaxRecords));
    }

    private static async Task<Results<Ok<SandboxRunResponse>, ValidationProblem, ProblemHttpResult>> Run(
        [FromForm] SandboxRunForm form, ClaimsPrincipal principal, SandboxService sandbox, PortalActionLog log, CancellationToken ct)
    {
        PortalUser user = PortalUserClaims.Of(principal);
        JsonObject? workflow;
        try
        {
            workflow = JsonNode.Parse(form.Config, documentOptions: new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            }) as JsonObject;
        }
        catch (JsonException)
        {
            workflow = null;
        }
        if (workflow is null)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["config"] = ["must be a JSON object"] });
        }
        if ((form.File is null) == (form.Text is null))
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["input"] = ["send either a file or text"] });
        }
        if (sandbox.Unavailable() is { } why)
        {
            return TypedResults.Problem(why, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        if (!sandbox.TryTakeRate(user.Id))
        {
            return TypedResults.Problem($"at most {sandbox.Options.RunsPerMinute} sandbox runs a minute", statusCode: StatusCodes.Status429TooManyRequests);
        }
        if (form.File is { } f && f.Length > sandbox.Options.MaxUploadBytes)
        {
            return TypedResults.Problem($"the file is larger than {sandbox.Options.MaxUploadBytes / (1024 * 1024)} MB",
                statusCode: StatusCodes.Status413PayloadTooLarge);
        }

        await using Stream? upload = form.File?.OpenReadStream();
        SandboxRun run = await sandbox.RunAsync(new SandboxInputData(
            workflow, form.File?.FileName ?? form.FileName ?? "paste.log", form.MachineName, upload, form.Text), ct);

        string workflowId = workflow["id"] is JsonValue idv && idv.TryGetValue(out string? id) ? id : "";
        long bytes = form.File?.Length ?? System.Text.Encoding.UTF8.GetByteCount(form.Text ?? "");
        // Who ran what, how big and how it ended: never the input text, the file name or the config.
        await log.RecordAsync(user, "sandbox.run", "workflow", workflowId, new JsonObject
        {
            ["bytes"] = bytes,
            ["outcome"] = run.Outcome.ToString(),
            ["durationMs"] = run.DurationMs,
        }, ct);

        switch (run.Outcome)
        {
            case SandboxOutcome.Ok when ReadResult(run.Result!) is { } response:
                return TypedResults.Ok(response with { DurationMs = run.DurationMs, EngineVersion = await sandbox.VersionAsync(ct) });
            case SandboxOutcome.Ok:
                // fbmcp-w's result does not fit this fbmcp-c (another version): say so instead of a 500.
                return TypedResults.Ok(new SandboxRunResponse
                {
                    Status = "failed",
                    Message = "the sandbox's fbmcp-w gave a result this fbmcp-c cannot read; check that their versions match",
                    DurationMs = run.DurationMs,
                });
            case SandboxOutcome.TooLarge:
                return TypedResults.Problem(run.Message, statusCode: StatusCodes.Status413PayloadTooLarge);
            case SandboxOutcome.Busy:
                return TypedResults.Problem(run.Message, statusCode: StatusCodes.Status503ServiceUnavailable);
            case SandboxOutcome.Disabled:
            case SandboxOutcome.LicenseError:
                return TypedResults.Problem(run.Message, statusCode: StatusCodes.Status503ServiceUnavailable);
            default:
                // Timeout, memory limit, crash: the run is over and nothing is left; say what stopped it.
                return TypedResults.Ok(new SandboxRunResponse
                {
                    Status = run.Outcome switch
                    {
                        SandboxOutcome.Timeout => "timeout",
                        SandboxOutcome.MemoryLimit => "memoryLimit",
                        SandboxOutcome.DiskLimit => "diskLimit",
                        _ => "failed",
                    },
                    Message = run.Message,
                    DurationMs = run.DurationMs,
                });
        }
    }

    private static readonly JsonSerializerOptions ResultJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>fbmcp-w's result as the response, or null when it does not fit (tests/TestData/sandbox/result.json).</summary>
    internal static SandboxRunResponse? ReadResult(JsonObject result)
    {
        try
        {
            return result.Deserialize<SandboxRunResponse>(ResultJson);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>The sandbox form: the config, and either <see cref="File"/> or <see cref="Text"/>.</summary>
internal sealed class SandboxRunForm
{
    /// <summary>The workflow config as JSON text.</summary>
    public string Config { get; set; } = "";

    /// <summary>The terminal for <c>terminal.source: machineName</c>.</summary>
    public string? MachineName { get; set; }

    /// <summary>The name a paste gets (for <c>terminal.source: archiveName</c> and the extract globs).</summary>
    public string? FileName { get; set; }

    /// <summary>Pasted log lines.</summary>
    public string? Text { get; set; }

    /// <summary>An uploaded log file or archive.</summary>
    public IFormFile? File { get; set; }
}

internal sealed record SandboxStatusDto(
    bool Available, string? Reason, string? EngineVersion, IReadOnlyList<string> AgentVersions,
    long MaxUploadBytes, int TimeoutSeconds, int MaxDetail, int MaxRecords);

/// <summary>
/// A sandbox run. <see cref="Status"/>: ok, invalid (config errors; nothing ran), failed, timeout, memoryLimit or
/// diskLimit.
/// </summary>
internal sealed record SandboxRunResponse
{
    public string Status { get; init; } = "ok";
    public string? Message { get; init; }
    public long DurationMs { get; init; }
    public string? EngineVersion { get; init; }
    public IReadOnlyList<SandboxIssueDto> Issues { get; init; } = [];
    public string? ConfigHash { get; init; }
    public SandboxRunDto? Run { get; init; }
    public SandboxLinesDto? Lines { get; init; }
    public IReadOnlyList<JsonObject> Rows { get; init; } = [];
    public long RowsTotal { get; init; }
    public IReadOnlyList<JsonObject> RuleRows { get; init; } = [];
    public long RuleRowsTotal { get; init; }
    public IReadOnlyList<SandboxEventDto> Events { get; init; } = [];
}

internal sealed record SandboxIssueDto(string Severity, string Path, string Message);

internal sealed record SandboxRunDto
{
    public string Status { get; init; } = "";
    public string? Error { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public IReadOnlyList<SandboxArchiveDto> Archives { get; init; } = [];
    public IReadOnlyList<SandboxFileDto> Files { get; init; } = [];
    public IReadOnlyList<SandboxTerminalDto> Terminals { get; init; } = [];
    public IReadOnlyList<SandboxSummaryRowDto> Summary { get; init; } = [];
    public IReadOnlyList<SandboxCategoryRowDto> Categories { get; init; } = [];
    public SandboxRulesDto? Rules { get; init; }
}

internal sealed record SandboxArchiveDto(string Path, long Size, string Status, int Files, string? Terminal);

internal sealed record SandboxFileDto(
    string InnerArchive, string Path, ulong Size, string ExtractStatus, string? ParseStatus,
    ulong RecordsSeen, ulong RecordsMatched, ulong RecordsMalformed, string? Error);

internal sealed record SandboxTerminalDto(string Archive, string? Terminal, string Source, string? HoldingArchive, string? File, string? Error);

internal sealed record SandboxSummaryRowDto(IReadOnlyDictionary<string, string> Group, long Matched, long? FirstTs, long? LastTs);

internal sealed record SandboxCategoryRowDto(string Name, string Value, string Day, long Matched);

internal sealed record SandboxRulesDto(IReadOnlyList<SandboxRuleCountersDto> Rules, IReadOnlyList<SandboxRuleSummaryDto> Summary);

internal sealed record SandboxRuleCountersDto(string Name, string Kind, long Hits, long Instances, long Dropped, long Untimed, long Unkeyed, long Truncated);

internal sealed record SandboxRuleSummaryDto(
    string Rule, string Outcome, string Terminal, string Day, long Count, long DurSumMs, long? DurMinMs, long? DurMaxMs,
    long? DurP50Ms, long? DurP95Ms);

internal sealed record SandboxLinesDto
{
    public long Total { get; init; }
    public long Matched { get; init; }
    public long StepOnly { get; init; }
    public long NotMatched { get; init; }
    public long Malformed { get; init; }
    public bool Truncated { get; init; }

    /// <summary>The input had more than <see cref="MaxRecords"/> lines: only those were read, and every count, row and
    /// flow is about them.</summary>
    public bool Limited { get; init; }

    /// <summary>The lines a run reads at most (0: no limit).</summary>
    public int MaxRecords { get; init; }
    public IReadOnlyList<SandboxConditionDto> Conditions { get; init; } = [];
    public IReadOnlyList<SandboxLineDto> Lines { get; init; } = [];
}

/// <summary>A condition or group of <c>parse.filter</c>; <see cref="Path"/> is a JSON pointer into the config.</summary>
internal sealed record SandboxConditionDto(int Index, string Path, string Text, int Probe);

/// <summary>A line and its verdict: matched, stepOnly, notMatched or malformed.</summary>
internal sealed record SandboxLineDto(
    string File, string? InnerArchive, ulong Line, string Text, bool TextTruncated, string Verdict,
    int? FailedCondition, IReadOnlyList<string> RuleSteps);

internal sealed record SandboxEventDto(string Type, DateTimeOffset Time, JsonObject Data);
