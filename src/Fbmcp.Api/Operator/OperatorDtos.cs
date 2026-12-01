// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

// Bodies of the operator API (docs/plan.md 6), the portal's client is generated from them.
using System.Text.Json;
using System.Text.Json.Nodes;
using Fbmcp.Api.Core.Configs;
using Fbmcp.Api.Core.Hashing;
using Fbmcp.Api.Core.Search;
using Fbmcp.Api.Data;

namespace Fbmcp.Api.Operator;

/// <summary>One page of a list. Every list in the operator API has this shape.</summary>
internal sealed record PageOf<T>(IReadOnlyList<T> Items, int Page, int PageSize, int Total);

internal sealed record MeDto(string Id, string Name, IReadOnlyList<string> Roles);

internal sealed record WorkflowDto(string Id, long LatestRevision, string? Description, DateTimeOffset UpdatedAt)
{
    public static WorkflowDto From(Workflow w) => new(w.Id, w.LatestRevision, w.Description, w.UpdatedAt);
}

internal sealed record RevisionDto(
    string WorkflowId, long Revision, string ETag, JsonObject Config, string? Hash, string Source, string? AgentId,
    string UpdatedBy, DateTimeOffset UpdatedAt, IReadOnlyList<string> Warnings)
{
    public static RevisionDto From(ConfigDocument d) =>
        new(d.WorkflowId, d.Revision, d.ETag, d.Config, d.Hash, d.Source, d.AgentId, d.UpdatedBy, d.UpdatedAt, d.Warnings);
}

internal sealed record StoreConfigRequest(JsonObject? Config);

internal sealed record ConfigChange(string Path, JsonNode? From, JsonNode? To);

internal sealed record CreateWorkRequest
{
    public required string WorkflowId { get; init; }
    public long? Revision { get; init; }
    public required IReadOnlyList<string> Archives { get; init; }

    /// <summary>"path=value" overrides. Stored for the agent; the API never shows the values again.</summary>
    public IReadOnlyList<string>? Sets { get; init; }

    public string? TargetAgentId { get; init; }

    /// <summary>Makes creation idempotent: the same requestId returns the same work item.</summary>
    public string? RequestId { get; init; }

    public string? WorkId { get; init; }
}

internal sealed record WorkItemDto(
    string WorkId, string WorkflowId, long? Revision, IReadOnlyList<string> Archives, IReadOnlyList<string> SetNames,
    string? TargetAgentId, string RequestedBy, string? RequestId, string Status, string? OfferedTo, string? ClaimedBy,
    DateTimeOffset? LeaseExpiresAt, bool CancelRequested, int Attempts, int MaxAttempts, string? RunId, string? ResultStatus,
    DateTimeOffset CreatedAt, DateTimeOffset? ClaimedAt, DateTimeOffset? FinishedAt, DateTimeOffset UpdatedAt)
{
    public static WorkItemDto From(WorkItem w) => new(
        w.WorkId, w.WorkflowId, w.Revision, w.Archives, w.Sets.Select(s => s.Split('=', 2)[0]).ToList(), w.TargetAgentId,
        w.RequestedBy, w.RequestId, w.Status, w.OfferedTo, w.ClaimedBy, w.LeaseExpiresAt, w.CancelRequested, w.Attempts,
        w.MaxAttempts, w.RunId, w.ResultStatus, w.CreatedAt, w.ClaimedAt, w.FinishedAt, w.UpdatedAt);
}

internal sealed record WorkQuery : PageQuery
{
    public string? Status { get; init; }
    public string? WorkflowId { get; init; }
    public string? AgentId { get; init; }
}

/// <summary>Paging fields for [AsParameters] queries.</summary>
internal record PageQuery
{
    public int? Page { get; init; }
    public int? PageSize { get; init; }

    public int P => Math.Max(1, Page ?? 1);
    public int Size => Math.Clamp(PageSize ?? 50, 1, 500);
}

internal sealed record RunDto(
    string RunId, string Origin, string? WorkId, string? CycleId, string AgentId, string WorkflowId, long? Revision,
    string? ConfigHash, string Status, long RowCount, long HashMismatchCount, long LastSeq, DateTimeOffset CreatedAt,
    DateTimeOffset? FirstEventAt, DateTimeOffset? LastEventAt, DateTimeOffset? FinishedAt)
{
    public static RunDto From(Run r) => new(
        r.RunId, r.Origin, r.WorkId, r.CycleId, r.AgentId, r.WorkflowId, r.Revision, r.ConfigHash, r.Status, r.RowCount,
        r.HashMismatchCount, r.LastSeq, r.CreatedAt, r.FirstEventAt, r.LastEventAt, r.FinishedAt);
}

internal sealed record RunDetailDto(RunDto Run, JsonObject? Result);

internal sealed record RunQuery : PageQuery
{
    public string? WorkflowId { get; init; }
    public string? AgentId { get; init; }
    public string? Origin { get; init; }
    public string? CycleId { get; init; }
    public string? WorkId { get; init; }
}

internal sealed record RunEventDto(long Seq, string Type, DateTimeOffset Time, JsonObject Data)
{
    public static RunEventDto From(RunEvent e) => new(e.Seq, e.Type, e.Time, JsonNode.Parse(e.Data) as JsonObject ?? []);
}

internal sealed record RowDto(
    long Id, DateTimeOffset ReceivedAt, string RunId, string Instance, string CycleId, string BackupDir, string Workflow,
    long? WorkflowRevision, string ConfigHash, string Terminal, string Archive, string InnerArchive, string File, long Line,
    string Raw, DateTimeOffset? Ts, long? EventTs, string? EventDate, string? EventTime, JsonObject Attrs, JsonObject Fields,
    string RowHash, string RowSimhash, int HashVersion, bool? HashOk, bool Indexed, double? Distance)
{
    public static RowDto From(ReportRow r, double? distance = null) => new(
        r.Id, r.ReceivedAt, r.RunId, r.Instance, r.CycleId, r.BackupDir, r.Workflow, r.WorkflowRevision, r.ConfigHash,
        r.Terminal, r.Archive, r.InnerArchive, r.File, r.Line, r.Raw, r.Ts, r.EventTs, r.EventDate, r.EventTime,
        JsonNode.Parse(r.Attrs) as JsonObject ?? [], JsonNode.Parse(r.Fields) as JsonObject ?? [],
        RowHashes.ToHex(r.RowHash), RowHashes.Describe(r.RowSimhash), r.HashVersion, r.HashOk, r.EmbeddingTextId is not null, distance);
}

internal record RowQuery : PageQuery
{
    public string? RunId { get; init; }
    public string? Workflow { get; init; }
    public string? Terminal { get; init; }
    public string? Archive { get; init; }
    public string? File { get; init; }
    public DateTimeOffset? From { get; init; }
    public DateTimeOffset? To { get; init; }

    /// <summary>Text the raw line contains (case-insensitive).</summary>
    public string? Text { get; init; }

    /// <summary>A JSON object the attributes must contain, for example {"level":"ERROR"}.</summary>
    public string? Attrs { get; init; }

    /// <summary>A JSON object the workflow's fields must contain.</summary>
    public string? Fields { get; init; }

    public bool? HashFailed { get; init; }

    public RowFilter ToFilter() => new()
    {
        RunId = RunId, Workflow = Workflow, Terminal = Terminal, Archive = Archive, File = File, From = From, To = To,
        Text = Text, Attrs = ValidObject(Attrs), Fields = ValidObject(Fields), HashFailed = HashFailed,
    };

    /// <summary>Null for text that is not a JSON object, so a bad filter matches nothing rather than failing.</summary>
    internal static string? ValidObject(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }
        try
        {
            return JsonNode.Parse(json) is JsonObject ? json : "{\"__invalid__\":true}";
        }
        catch (JsonException)
        {
            return "{\"__invalid__\":true}";
        }
    }
}

internal sealed record SimilarQuery : RowQuery
{
    public int? Limit { get; init; }
    public int? MaxDistance { get; init; }

    public int L => Math.Clamp(Limit ?? 50, 1, 500);
}

internal sealed record AskRequest
{
    public required string Question { get; init; }
    public int? Limit { get; init; }
    public string? Workflow { get; init; }
    public string? Terminal { get; init; }
    public DateTimeOffset? From { get; init; }
    public DateTimeOffset? To { get; init; }
}

internal sealed record SimilarRowsDto(string Outcome, IReadOnlyList<RowDto> Rows);

internal sealed record SummaryDto(
    string RunId, string GroupKey, JsonObject GroupValues, string? Terminal, string Workflow, long? WorkflowRevision,
    string ConfigHash, string Instance, string CycleId, long Matched, DateTimeOffset? FirstTs, DateTimeOffset? LastTs,
    string Source, DateTimeOffset ReceivedAt)
{
    public static SummaryDto From(RunSummary s) => new(
        s.RunId, s.GroupKey, JsonNode.Parse(s.GroupValues) as JsonObject ?? [], s.Terminal, s.Workflow, s.WorkflowRevision,
        s.ConfigHash, s.Instance, s.CycleId, s.Matched, s.FirstTs, s.LastTs, s.Source, s.ReceivedAt);
}

/// <summary>The row filters, a time range (required) and how to bucket it.</summary>
internal sealed record RowHistogramQuery
{
    public string? RunId { get; init; }
    public string? Workflow { get; init; }
    public string? Terminal { get; init; }
    public string? Archive { get; init; }
    public string? File { get; init; }

    /// <summary>Event time, required.</summary>
    public DateTimeOffset? From { get; init; }

    /// <summary>Event time, exclusive, required.</summary>
    public DateTimeOffset? To { get; init; }

    public string? Text { get; init; }
    public string? Attrs { get; init; }
    public string? Fields { get; init; }
    public bool? HashFailed { get; init; }

    /// <summary>The most buckets wanted (1-2000, default 200). The width is picked from a fixed ladder.</summary>
    public int? Buckets { get; init; }

    /// <summary>"terminal", "workflow", "archive" or "file"; empty for one series.</summary>
    public string? By { get; init; }

    /// <summary>The most series (1-20, default 8); the rest are added up in one series with a null key.</summary>
    public int? MaxSeries { get; init; }

    public RowFilter ToFilter() => new()
    {
        RunId = RunId, Workflow = Workflow, Terminal = Terminal, Archive = Archive, File = File, From = From, To = To,
        Text = Text, Attrs = RowQuery.ValidObject(Attrs), Fields = RowQuery.ValidObject(Fields), HashFailed = HashFailed,
    };
}

/// <summary>The row filters, a time range (required), and the numeric field to read.</summary>
internal sealed record RowSeriesQuery
{
    public string? RunId { get; init; }
    public string? Workflow { get; init; }
    public string? Terminal { get; init; }
    public string? Archive { get; init; }
    public string? File { get; init; }

    /// <summary>Event time, required.</summary>
    public DateTimeOffset? From { get; init; }

    /// <summary>Event time, exclusive, required.</summary>
    public DateTimeOffset? To { get; init; }

    public string? Text { get; init; }
    public string? Attrs { get; init; }
    public string? Fields { get; init; }
    public bool? HashFailed { get; init; }

    /// <summary>The value's name, required: letters, digits, '_', '.', '-'.</summary>
    public string? Field { get; init; }

    /// <summary>"fields" (default) or "attrs".</summary>
    public string? Source { get; init; }

    /// <summary>The most buckets wanted (1-4000, default 400), usually about one per pixel.</summary>
    public int? Buckets { get; init; }

    public RowFilter ToFilter() => new()
    {
        RunId = RunId, Workflow = Workflow, Terminal = Terminal, Archive = Archive, File = File, From = From, To = To,
        Text = Text, Attrs = RowQuery.ValidObject(Attrs), Fields = RowQuery.ValidObject(Fields), HashFailed = HashFailed,
    };
}

/// <summary>
/// A numeric value per bucket: bucket i covers [start + i × bucketSeconds, start + (i + 1) × bucketSeconds).
/// Empty buckets have a count of 0 and null values.
/// </summary>
internal sealed record RowSeriesDto(
    DateTimeOffset Start, long BucketSeconds, int Buckets, long Total, IReadOnlyList<long> Counts,
    IReadOnlyList<double?> Min, IReadOnlyList<double?> Max, IReadOnlyList<double?> Avg,
    IReadOnlyList<double?> First, IReadOnlyList<double?> Last);

internal sealed record HistogramSeriesDto(string? Key, long Total, IReadOnlyList<long> Counts);

/// <summary>Bucket i covers [start + i × bucketSeconds, start + (i + 1) × bucketSeconds).</summary>
internal sealed record RowHistogramDto(DateTimeOffset Start, long BucketSeconds, int Buckets, long Total, IReadOnlyList<HistogramSeriesDto> Series);

internal sealed record SummaryQuery : PageQuery
{
    public string? RunId { get; init; }
    public string? Workflow { get; init; }
    public string? Terminal { get; init; }
    public string? ConfigHash { get; init; }

    /// <summary>Event time: summaries whose events (first_ts to last_ts) overlap [From, To).</summary>
    public DateTimeOffset? From { get; init; }

    /// <summary>Event time, exclusive. See <see cref="From"/>.</summary>
    public DateTimeOffset? To { get; init; }

    /// <summary>For totals: "terminal", "day" or "terminal,day".</summary>
    public string? By { get; init; }

    public SummaryFilter ToFilter() => new(RunId, Workflow, Terminal, ConfigHash, From, To);
}

internal sealed record SummaryTotalDto(string? Terminal, DateOnly? Day, long Matched, int Runs, DateTimeOffset? FirstTs, DateTimeOffset? LastTs);

internal sealed record AgentDto(
    string Id, string? DisplayName, bool Online, bool Disabled, string? Host, string? FbmcpVersion, JsonObject? Native,
    IReadOnlyList<string> Workflows, int? MaxConcurrentRuns, DateTimeOffset? RegisteredAt, DateTimeOffset? LastSeenAt, DateTimeOffset CreatedAt);

internal sealed record CreateAgentRequest(string Id, string? DisplayName);

internal sealed record CredentialDto(
    Guid Id, string AgentId, string Name, string TokenPrefix, DateTimeOffset CreatedAt, string CreatedBy,
    DateTimeOffset? ExpiresAt, DateTimeOffset? RevokedAt, DateTimeOffset? LastUsedAt)
{
    public static CredentialDto From(AgentCredential c) =>
        new(c.Id, c.AgentId, c.Name, c.TokenPrefix, c.CreatedAt, c.CreatedBy, c.ExpiresAt, c.RevokedAt, c.LastUsedAt);
}

internal sealed record CreateCredentialRequest(string Name, DateTimeOffset? ExpiresAt);

/// <summary>The token is shown here once and never again.</summary>
internal sealed record CreatedCredentialDto(CredentialDto Credential, string Token);

internal sealed record AuditChainDto(
    string AgentId, long VerifiedThroughSeq, string LastHash, long? BrokenAtSeq, string? BrokenReason, DateTimeOffset? BrokenAt, DateTimeOffset UpdatedAt)
{
    public static AuditChainDto From(AuditChain c) =>
        new(c.AgentId, c.VerifiedThroughSeq, c.LastHash, c.BrokenAtSeq, c.BrokenReason, c.BrokenAt, c.UpdatedAt);
}

internal sealed record AuditEntryDto(string AgentId, long Seq, string Type, DateTimeOffset Time, string? RunId, string? Actor, JsonObject Entry)
{
    public static AuditEntryDto From(AuditEntryCopy a) =>
        new(a.AgentId, a.Seq, a.Type, a.Time, a.RunId, a.Actor, JsonNode.Parse(a.Raw) as JsonObject ?? []);
}

internal sealed record AuditQuery : PageQuery
{
    public string? RunId { get; init; }
    public string? Type { get; init; }
    public DateTimeOffset? From { get; init; }
    public DateTimeOffset? To { get; init; }
}

internal sealed record EmbeddingModelDto(string Id, int Dimensions, string Status, DateTimeOffset CreatedAt, DateTimeOffset? ActivatedAt, long Vectors, long Texts);

internal sealed record PortalActionDto(long Id, DateTimeOffset Time, string UserId, string UserName, string Action, string TargetType, string TargetId, JsonObject? Data)
{
    public static PortalActionDto From(PortalAction a) => new(
        a.Id, a.Time, a.UserId, a.UserName, a.Action, a.TargetType, a.TargetId, a.Data is null ? null : JsonNode.Parse(a.Data) as JsonObject);
}

internal sealed record ActivityQuery : PageQuery
{
    public string? TargetType { get; init; }
    public string? TargetId { get; init; }
}
