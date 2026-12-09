// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

// Bodies of the operator API (docs/features/operator-api.md), the portal's client is generated from them.
using System.Text.Json;
using System.Text.Json.Nodes;
using Fbmcp.Api.Core.Configs;
using Fbmcp.Api.Core.Rules;
using Fbmcp.Api.Core.Search;
using Fbmcp.Api.Data;

namespace Fbmcp.Api.Operator;

/// <summary>One page of a list. Every list in the operator API has this shape.</summary>
internal sealed record PageOf<T>(IReadOnlyList<T> Items, int Page, int PageSize, int Total);

internal sealed record MeDto(string Id, string Name, IReadOnlyList<string> Roles);

/// <summary>A workflow; <see cref="Dataset"/> is the latest revision's dataset block (docs/features/datasets.md), null for plain events.</summary>
internal sealed record WorkflowDto(string Id, long LatestRevision, string? Description, DateTimeOffset UpdatedAt, JsonObject? Thresholds,
    JsonObject? Dataset, SnapshotDto? Snapshot)
{
    public static WorkflowDto From(Workflow w, JsonObject? dataset, Fbmcp.Api.Core.Configs.CommittedSnapshot? snapshot = null) =>
        new(w.Id, w.LatestRevision, w.Description, w.UpdatedAt, ParseThresholds(w.Thresholds), dataset,
            snapshot is null ? null : new SnapshotDto(snapshot.RunId, snapshot.At, snapshot.Rows));

    internal static JsonObject? ParseThresholds(string? json) => json is null ? null : JsonNode.Parse(json) as JsonObject;
}

/// <summary>A snapshot workflow's current data (docs/features/datasets.md): the committed run, when it committed, its rows.</summary>
internal sealed record SnapshotDto(string RunId, DateTimeOffset At, long Rows);

internal sealed record RevisionDto(
    string WorkflowId, long Revision, string ETag, JsonObject Config, string? Hash, string Source, string? AgentId,
    string UpdatedBy, DateTimeOffset UpdatedAt, IReadOnlyList<string> Warnings)
{
    public static RevisionDto From(ConfigDocument d) =>
        new(d.WorkflowId, d.Revision, d.ETag, d.Config, d.Hash, d.Source, d.AgentId, d.UpdatedBy, d.UpdatedAt, d.Warnings);
}

internal sealed record StoreConfigRequest(JsonObject? Config);

/// <summary>The thresholds a workflow overrides; null or an empty object goes back to the portal's defaults.</summary>
internal sealed record StoreThresholdsRequest(JsonObject? Thresholds);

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
    string? ConfigHash, string Status, long RowCount, long LastSeq, DateTimeOffset CreatedAt,
    DateTimeOffset? FirstEventAt, DateTimeOffset? LastEventAt, DateTimeOffset? FinishedAt, string? Snapshot)
{
    public static RunDto From(Run r) => new(
        r.RunId, r.Origin, r.WorkId, r.CycleId, r.AgentId, r.WorkflowId, r.Revision, r.ConfigHash, r.Status, r.RowCount,
        r.LastSeq, r.CreatedAt, r.FirstEventAt, r.LastEventAt, r.FinishedAt, r.Snapshot);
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
    string Raw, DateTimeOffset? Ts, long? EventTs, string? EventDate, string? EventTime, JsonObject Attrs, string Rule,
    IReadOnlyList<string> Masked)
{
    /// <summary>
    /// The row as the caller may see it: the workflow's personal fields masked, unless <paramref name="personal"/>
    /// is empty (no personal fields, or an admin). <see cref="Masked"/> names what was hidden ("raw": the whole line).
    /// </summary>
    public static RowDto From(ReportRow r, IReadOnlySet<string>? personal = null)
    {
        JsonObject attrs = JsonNode.Parse(r.Attrs) as JsonObject ?? [];
        (JsonObject shownAttrs, string raw, IReadOnlyList<string> masked) = PersonalMask.Apply(attrs, r.Raw, personal ?? EmptySet);
        return new(
            r.Id, r.ReceivedAt, r.RunId, r.Instance, r.CycleId, r.BackupDir, r.Workflow, r.WorkflowRevision, r.ConfigHash,
            r.Terminal, r.Archive, r.InnerArchive, r.File, r.Line, raw, r.Ts, r.EventTs, r.EventDate, r.EventTime,
            shownAttrs, r.Rule, masked);
    }

    private static readonly HashSet<string> EmptySet = [];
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



    /// <summary>Empty for match rows (the default); a rule's name for its rule rows, one per instance (docs/features/rules.md).</summary>
    public string? Rule { get; init; }

    public RowFilter ToFilter() => new()
    {
        RunId = RunId, Workflow = Workflow, Terminal = Terminal, Archive = Archive, File = File, From = From, To = To,
        Text = Text, Attrs = ValidObject(Attrs), Rule = Rule ?? "",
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

    /// <summary>The most buckets wanted (1-2000, default 200). The width is picked from a fixed ladder.</summary>
    public int? Buckets { get; init; }

    /// <summary>"terminal", "workflow", "archive" or "file"; empty for one series.</summary>
    public string? By { get; init; }

    /// <summary>The most series (1-20, default 8); the rest are added up in one series with a null key.</summary>
    public int? MaxSeries { get; init; }


    /// <summary>Empty for match rows (the default); a rule's name for its rule rows, one per instance (docs/features/rules.md).</summary>
    public string? Rule { get; init; }

    public RowFilter ToFilter() => new()
    {
        RunId = RunId, Workflow = Workflow, Terminal = Terminal, Archive = Archive, File = File, From = From, To = To,
        Text = Text, Attrs = RowQuery.ValidObject(Attrs), Rule = Rule ?? "",
    };
}

/// <summary>The row filters, a time range (required), and the numeric attribute to read.</summary>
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

    /// <summary>The attribute to read, required: letters, digits, '_', '.', '-'.</summary>
    public string? Attr { get; init; }

    /// <summary>The most buckets wanted (1-4000, default 400), usually about one per pixel.</summary>
    public int? Buckets { get; init; }


    /// <summary>Empty for match rows (the default); a rule's name for its rule rows, one per instance (docs/features/rules.md).</summary>
    public string? Rule { get; init; }

    public RowFilter ToFilter() => new()
    {
        RunId = RunId, Workflow = Workflow, Terminal = Terminal, Archive = Archive, File = File, From = From, To = To,
        Text = Text, Attrs = RowQuery.ValidObject(Attrs), Rule = Rule ?? "",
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

/// <summary>The row filters and a time range (required); the numeric attributes the matching rows have.</summary>
internal sealed record RowAttrsQuery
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


    /// <summary>Empty for match rows (the default); a rule's name for its rule rows, one per instance (docs/features/rules.md).</summary>
    public string? Rule { get; init; }

    public RowFilter ToFilter() => new()
    {
        RunId = RunId, Workflow = Workflow, Terminal = Terminal, Archive = Archive, File = File, From = From, To = To,
        Rule = Rule ?? "",
    };
}

/// <summary>A numeric attribute: how many numeric values it has in the range, and their minimum and maximum.</summary>
internal sealed record RowAttrDto(string Attr, long Count, double Min, double Max);

internal sealed record HistogramSeriesDto(string? Key, long Total, IReadOnlyList<long> Counts);

/// <summary>Bucket i covers [start + i × bucketSeconds, start + (i + 1) × bucketSeconds).</summary>
internal sealed record RowHistogramDto(DateTimeOffset Start, long BucketSeconds, int Buckets, long Total, IReadOnlyList<HistogramSeriesDto> Series);

internal sealed record SummaryQuery : PageQuery
{
    public string? RunId { get; init; }

    /// <summary>One workflow id, or several separated by commas (any of them).</summary>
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

internal sealed record SummaryTotalDto(string? Workflow, string? Terminal, DateOnly? Day, long Matched, int Runs, DateTimeOffset? FirstTs, DateTimeOffset? LastTs);

/// <summary>One workflow's measure over one dimension (docs/features/measures.md).</summary>
internal sealed record MeasureQuery : PageQuery
{
    /// <summary>The workflow (one id).</summary>
    public string? Workflow { get; init; }

    /// <summary>A dimension field of the dataset, "@source" for the row's source, or empty for every row.</summary>
    public string? Dimension { get; init; }

    /// <summary>A measure field of the dataset, or empty for the row count.</summary>
    public string? Measure { get; init; }

    /// <summary>First UTC day. With From or To, rows without a time are left out.</summary>
    public DateOnly? From { get; init; }

    /// <summary>The UTC day after the last.</summary>
    public DateOnly? To { get; init; }

    /// <summary>Only the values that contain this text, case ignored.</summary>
    public string? Search { get; init; }

    /// <summary>n (default), sum, mean, min, max or value.</summary>
    public string? Sort { get; init; }

    /// <summary>Largest first (the default, except for value).</summary>
    public bool? Desc { get; init; }

    /// <summary>For the distribution: the dimension value ("" with no dimension).</summary>
    public string? Value { get; init; }
}

/// <summary>A measure over the rows of one dimension value. Mean and quantiles are null without numbers; for the row
/// count (measure "") N is the number of rows.</summary>
internal sealed record MeasureTotalDto(
    string Value, long N, long Invalid, double Sum, double? Mean, double? Min, double? Max, double? P10, double? P50, double? P90, int Runs);

internal sealed record MeasurePointDto(double Value, long Count);

/// <summary>One export of a snapshot workflow: its run, when it committed, and how many rows it had.</summary>
internal sealed record ExportSideDto(string RunId, DateTimeOffset At, long Rows);

/// <summary>
/// One dimension value's measure in the replaced and the current export. Measure "" is the row count (no means). A side
/// is null when the value was not in that export. Score: the relative change it is ranked by.
/// </summary>
internal sealed record MeasureChangeDto(
    string Dimension, string Value, string Measure, long? BeforeN, double? BeforeMean, long? AfterN, double? AfterMean, double Score);

/// <summary>The replaced export (null before a second one), the current one, and the largest changes between them.</summary>
internal sealed record MeasureChangesDto(ExportSideDto? Previous, ExportSideDto? Current, IReadOnlyList<MeasureChangeDto> Items);

/// <summary>One column of a subject join: a workflow and a measure aggregate, the row count, or a dimension value.</summary>
internal sealed record JoinColumnRequest
{
    /// <summary>The key in each row's <c>values</c>; defaults to "workflow.kind.field". Unique in the request.</summary>
    public string? Name { get; init; }

    /// <summary>The workflow (one id) whose dataset has a subject field.</summary>
    public string? Workflow { get; init; }

    /// <summary>mean, sum, min or max of a measure, count (rows), or dimension (the value the subject has most often).</summary>
    public string? Kind { get; init; }

    /// <summary>The measure field (mean, sum, min, max) or the dimension field (dimension). Empty for count.</summary>
    public string? Field { get; init; }
}

/// <summary>Columns of workflows to put side by side by subject, a day range, a sort and a page.</summary>
internal sealed record JoinRequest
{
    public IReadOnlyList<JoinColumnRequest>? Columns { get; init; }

    /// <summary>First UTC day. With From or To, rows without a time are left out.</summary>
    public DateOnly? From { get; init; }

    /// <summary>The UTC day after the last.</summary>
    public DateOnly? To { get; init; }

    /// <summary>"subject" (default) or a column name. Subjects without a value sort last.</summary>
    public string? Sort { get; init; }

    /// <summary>Descending; false by default.</summary>
    public bool? Desc { get; init; }

    /// <summary>Page, from 1 (default 1).</summary>
    public int? Page { get; init; }

    /// <summary>1-500 (default 100).</summary>
    public int? PageSize { get; init; }
}

/// <summary>One subject; <see cref="Values"/> has every column by name, null when the subject has no value there.</summary>
internal sealed record JoinRowDto(string Subject, IReadOnlyDictionary<string, object?> Values);

internal sealed record JoinColumnDto(string Name, string Workflow, string Kind, string Field);

/// <summary>A workflow's subjects, and the join's subjects it has no rows for.</summary>
internal sealed record JoinWorkflowDto(string Workflow, long Subjects, long Missing);

/// <summary>Subjects of all columns' workflows, one row each. <see cref="Matched"/> subjects are in every workflow.</summary>
internal sealed record JoinDto(
    string SubjectField, IReadOnlyList<JoinColumnDto> Columns, IReadOnlyList<JoinRowDto> Items, int Page, int PageSize, int Total,
    long Matched, IReadOnlyList<JoinWorkflowDto> Workflows);

/// <summary>The spread of a measure: exact values while there are at most 64 distinct ones, else 1% buckets.</summary>
internal sealed record MeasureDistributionDto(
    long N, long Invalid, double Sum, double? Mean, double? Min, double? Max, bool Exact,
    double? P10, double? P25, double? P50, double? P75, double? P90, IReadOnlyList<MeasurePointDto> Points);

internal sealed record CategoryQuery : PageQuery
{
    public string? RunId { get; init; }
    public string? Workflow { get; init; }

    /// <summary>The category name (one entry of the workflow's "categories" config).</summary>
    public string? Name { get; init; }

    /// <summary>Event time: category rows whose events (first_ts to last_ts) overlap [From, To).</summary>
    public DateTimeOffset? From { get; init; }

    /// <summary>Event time, exclusive. See <see cref="From"/>.</summary>
    public DateTimeOffset? To { get; init; }

    /// <summary>Only the values that contain this text, case ignored.</summary>
    public string? Search { get; init; }

    /// <summary>Only these values (repeat the parameter). For totals: the series to draw, at most 20.</summary>
    public string[]? Value { get; init; }

    /// <summary>For totals without <see cref="Value"/>: the top values to draw (1-20, default 8). The rest are left out, not added up.</summary>
    public int? MaxSeries { get; init; }

    /// <summary>For totals: "day" for one bucket per UTC day, or empty for one total per value.</summary>
    public string? By { get; init; }

    public CategoryFilter ToFilter() => new(RunId, Workflow, Name, From, To, Search, Value);
}

/// <summary>One category value's totals, most matches first (the ranking panel).</summary>
internal sealed record CategoryTotalDto(string Name, string Value, long Matched, int Runs, DateTimeOffset? FirstTs, DateTimeOffset? LastTs);

/// <summary>One category value's matches on one day; a null value is everything past the top series.</summary>
internal sealed record CategorySeriesDto(DateOnly? Day, string Name, string Value, long Matched, int Runs);

internal sealed record RuleStepDto(string Name, string Mode);

/// <summary>
/// A rule from the workflow's latest revision. inConfig is false for a rule that has results but is no longer
/// configured; its kind and steps are then null and empty.
/// </summary>
internal sealed record RuleDto(
    string Workflow, string Name, string? Kind, string? Description, string? Within, IReadOnlyList<RuleStepDto> Steps,
    bool InConfig, bool HasResults)
{
    public static RuleDto From(RuleInfo r) => new(
        r.Workflow, r.Name, r.Kind, r.Description, r.Within, [.. r.Steps.Select(s => new RuleStepDto(s.Name, s.Mode))], r.InConfig, r.HasResults);
}

/// <summary>The query of GET /api/v1/reports. Days are UTC calendar days, both ends included.</summary>
internal sealed record ReportQuery
{
    /// <summary>One workflow id, or several separated by commas (1-20).</summary>
    public string? Workflow { get; init; }

    /// <summary>The first day of the range (yyyy-MM-dd).</summary>
    public DateOnly? From { get; init; }

    /// <summary>The last day of the range, included. At most 366 days.</summary>
    public DateOnly? To { get; init; }

    /// <summary>The first day to compare with. Default: as many days as the range, right before it.</summary>
    public DateOnly? CompareFrom { get; init; }

    /// <summary>The last day to compare with, included. Give it with <see cref="CompareFrom"/>.</summary>
    public DateOnly? CompareTo { get; init; }

    /// <summary>auto (default: days up to 31 days, weeks up to 180, months above), day, week or month.</summary>
    public string? Granularity { get; init; }

    /// <summary>How many terminals and category values to list (1-50, default 10).</summary>
    public int? Top { get; init; }
}

internal sealed record RuleQuery
{
    public string? Workflow { get; init; }
    public string? Rule { get; init; }
    public string? RunId { get; init; }
    public string? Terminal { get; init; }

    /// <summary>completed, failed, timeout or abandoned.</summary>
    public string? Outcome { get; init; }

    /// <summary>Event time: the instances' first step. Required for the histogram and durations.</summary>
    public DateTimeOffset? From { get; init; }

    /// <summary>Event time, exclusive. See <see cref="From"/>.</summary>
    public DateTimeOffset? To { get; init; }

    /// <summary>
    /// For totals: any of "day", "terminal", "outcome", comma-separated (default none: one total per rule).
    /// For the histogram: "outcome", "terminal" or empty.
    /// </summary>
    public string? By { get; init; }

    /// <summary>For the histogram and durations: the most buckets (1-2000). Buckets are at least a minute wide.</summary>
    public int? Buckets { get; init; }

    /// <summary>For the histogram: the most series before the rest fold into one with a null key (1-20, default 8).</summary>
    public int? MaxSeries { get; init; }

    public RuleFilter ToFilter() => new(Workflow, Rule, RunId, Terminal, Outcome, From, To);
}

/// <summary>Durations in whole milliseconds over the instances that have one; percentiles are within 1%.</summary>
internal sealed record RuleDurationsDto(long Count, long? Min, double? Avg, long? Max, long? P50, long? P95, long? P99)
{
    public static RuleDurationsDto From(RuleDurations d) => new(d.Count, d.Min, d.Avg, d.Max, d.P50, d.P95, d.P99);
}

internal sealed record RuleTotalDto(
    string Rule, DateOnly? Day, string? Terminal, string? Outcome, long Count, int Runs, RuleDurationsDto Durations,
    DateTimeOffset? FirstTs, DateTimeOffset? LastTs, string? Workflow);

/// <summary>Point i covers [start + i × bucketSeconds, start + (i + 1) × bucketSeconds).</summary>
internal sealed record RuleDurationSeriesDto(DateTimeOffset Start, long BucketSeconds, int Buckets, IReadOnlyList<RuleDurationsDto> Points);

internal sealed record AgentDto(
    string Id, string? DisplayName, bool Online, bool Disabled, string? Host, string? FbmcpVersion, JsonObject? Native,
    IReadOnlyList<string> Workflows, int? MaxConcurrentRuns, DateTimeOffset? RegisteredAt, DateTimeOffset? LastSeenAt, DateTimeOffset CreatedAt,
    JsonObject? Licenses = null);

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

/// <summary>
/// A dashboard. Send its eTag as If-Match when you save it. Filters is null when the filter bar sets nothing; folder
/// is null when it is in none.
/// Mine is false for another user's shared dashboard, which is read-only; ownerName says whose it is.
/// </summary>
internal sealed record DashboardDto(
    Guid Id, string Title, IReadOnlyList<Fbmcp.Api.Core.Dashboards.DashboardTile> Tiles, string ETag, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
    Fbmcp.Api.Core.Dashboards.DashboardFilters? Filters, Fbmcp.Api.Core.Dashboards.DashboardVisibility Visibility, bool Mine, string OwnerName,
    string Access, int SharedWith, string? Folder = null)
{
    public static DashboardDto From(Fbmcp.Api.Core.Dashboards.DashboardDocument d, string userId) =>
        new(d.Id, d.Title, d.Tiles, d.ETag, d.CreatedAt, d.UpdatedAt, d.Filters, d.Visibility, d.OwnerId == userId, d.OwnerName, d.Access, d.SharedWith, d.Folder);
}

/// <summary>
/// The whole dashboard: a title (1-80 characters), at most 24 tiles in order, the filter bar (optional; left out or
/// null, the dashboard has none), who may read it (optional; left out, only the owner), and its folder
/// (optional, 1-40 characters; left out or null, none).
/// </summary>
internal sealed record SaveDashboardRequest(
    string? Title, IReadOnlyList<Fbmcp.Api.Core.Dashboards.DashboardTile>? Tiles, Fbmcp.Api.Core.Dashboards.DashboardFilters? Filters = null,
    Fbmcp.Api.Core.Dashboards.DashboardVisibility? Visibility = null, string? Folder = null);

/// <summary>One user a dashboard is shared with: "view" or "edit".</summary>
internal sealed record DashboardShareDto(string UserId, string Access, string? Name);

/// <summary>Everyone the dashboard is shared with by name, replacing the list (empty: nobody).</summary>
internal sealed record SaveSharesRequest(IReadOnlyList<DashboardShareDto>? Shares);

/// <summary>A user who has signed in to the portal, for the share dialog.</summary>
internal sealed record PortalUserDto(string UserId, string Name);

/// <summary>The user's workflow groups, in order, and the ETag to send back as If-Match.</summary>
internal sealed record WorkflowGroupsDto(IReadOnlyList<Fbmcp.Api.Core.WorkflowGroups.WorkflowGroup> Groups, string ETag);

/// <summary>
/// All of the user's workflow groups, replacing the saved ones (empty: none). At most 50, each with a name
/// (1-40 characters, unique ignoring case) and 2-20 workflow ids.
/// </summary>
internal sealed record SaveWorkflowGroupsRequest(IReadOnlyList<Fbmcp.Api.Core.WorkflowGroups.WorkflowGroup>? Groups);

internal sealed record OverviewDayDto(DateOnly Day, long Matched);

internal sealed record OverviewTerminalDto(string Terminal, long Count);

/// <summary>One rule's flows in one window; failures is failed plus timed out, timed the flows with a duration.</summary>
internal sealed record OverviewRuleWindowDto(long Count, long Completed, long Failures, long Failed, long Timed, long? P95);

internal sealed record OverviewRuleDto(string Rule, string? Kind, OverviewRuleWindowDto Last24h, OverviewRuleWindowDto Baseline);

internal sealed record OverviewWorkflowDto(
    string Workflow, string? Description, IReadOnlyList<OverviewDayDto> Days, DateTimeOffset? LastTs, long Last24h,
    IReadOnlyList<OverviewTerminalDto> Terminals24h, IReadOnlyList<OverviewTerminalDto> TerminalBaseline, IReadOnlyList<OverviewRuleDto> Rules,
    JsonObject? Thresholds)
{
    public static OverviewWorkflowDto From(OverviewWorkflow w) => new(
        w.Workflow, w.Description, [.. w.Days.Select(d => new OverviewDayDto(d.Day, d.Matched))], w.LastTs, w.Last24h,
        [.. w.Terminals24h.Select(t => new OverviewTerminalDto(t.Terminal, t.Count))],
        [.. w.TerminalBaseline.Select(t => new OverviewTerminalDto(t.Terminal, t.Count))],
        [.. w.Rules.Select(r => new OverviewRuleDto(r.Rule, r.Kind, Window(r.Last24h), Window(r.Baseline)))],
        WorkflowDto.ParseThresholds(w.Thresholds));

    private static OverviewRuleWindowDto Window(OverviewRuleWindow w) => new(w.Count, w.Completed, w.Failures, w.Failed, w.Timed, w.P95);
}

/// <summary>Every workflow's numbers for the Overview: the last 24 hours before <c>at</c> against the baseline days.</summary>
internal sealed record OverviewDto(DateTimeOffset At, int BaselineDays, IReadOnlyList<OverviewWorkflowDto> Workflows);
