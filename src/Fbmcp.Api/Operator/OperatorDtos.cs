// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

// Bodies of the operator API, the portal's client is generated from them.
using System.Text.Json;
using System.Text.Json.Nodes;
using Fbmcp.Api.Core.Configs;
using Fbmcp.Api.Core.Rules;
using Fbmcp.Api.Core.Search;
using Fbmcp.Api.Data;

namespace Fbmcp.Api.Operator;

/// <summary>One page of a list. Every list in the operator API has this shape.</summary>
internal sealed record PageOf<T>(IReadOnlyList<T> Items, int Page, int PageSize, int Total);


/// <summary>
/// A workflow; <see cref="Dataset"/> is the latest revision's dataset block, null for plain
/// events. <see cref="Preset"/> is its domain: the one the dataset names, else the one its fields suggest.
/// <see cref="Source"/> is "api" or "db" for a workflow that reads a source, null for archives.
/// </summary>
internal sealed record WorkflowDto(string Id, long LatestRevision, string? Description, DateTimeOffset UpdatedAt, JsonObject? Thresholds,
    JsonObject? Dataset, DedupeDto? Dedupe, string Preset, string? Source)
{
    public static WorkflowDto From(Workflow w, JsonObject? dataset, Fbmcp.Api.Core.Configs.DedupedData? deduped, string? source) =>
        new(w.Id, w.LatestRevision, w.Description, w.UpdatedAt, ParseThresholds(w.Thresholds), dataset,
            deduped is null ? null : new DedupeDto(deduped.RunId, deduped.At, deduped.Rows),
            Fbmcp.Api.Core.Configs.Presets.Of(dataset, w.Id), source);

    internal static JsonObject? ParseThresholds(string? json) => json is null ? null : JsonNode.Parse(json) as JsonObject;
}

/// <summary>A dedupe workflow's stored data: its last deduped run, when, and the rows stored now.</summary>
internal sealed record DedupeDto(string RunId, DateTimeOffset At, long Rows);

internal sealed record RevisionDto(
    string WorkflowId, long Revision, string ETag, JsonObject Config, string? Hash, string Source, string? AgentId,
    string UpdatedBy, DateTimeOffset UpdatedAt, IReadOnlyList<string> Warnings)
{
    /// <summary>The config's parts that say what the data is. The rest says where it comes from and how it is read.</summary>
    private static readonly string[] AboutTheData = ["description", "categories", "summary", "dataset"];

    public static RevisionDto From(ConfigDocument d) =>
        new(d.WorkflowId, d.Revision, d.ETag, d.Config, d.Hash, d.Source, d.AgentId, d.UpdatedBy, d.UpdatedAt, d.Warnings);

    /// <summary>For a customer: what the data is, without who changed it and where it comes from.</summary>
    public static RevisionDto ForCustomer(ConfigDocument d) => From(d) with
    {
        Config = new JsonObject(AboutTheData.Where(d.Config.ContainsKey).Select(k => KeyValuePair.Create(k, d.Config[k]?.DeepClone()))),
        AgentId = null,
        UpdatedBy = "",
        Warnings = [],
    };
}

internal sealed record StoreConfigRequest(JsonObject? Config);

internal sealed record WorkflowDeleteResponseDto(
    string WorkflowId,
    IReadOnlyList<string> DetachedAgents);

internal sealed record SetAgentWorkflowsRequest(IReadOnlyList<string>? Workflows);

/// <summary>The thresholds a workflow overrides; null or an empty object goes back to the portal's defaults.</summary>
internal sealed record StoreThresholdsRequest(JsonObject? Thresholds);

internal sealed record ConfigChange(string Path, JsonNode? From, JsonNode? To);

internal sealed record CreateWorkRequest
{
    public required string WorkflowId { get; init; }
    public long? Revision { get; init; }
    /// <summary>Archive paths on the agent. Empty for a workflow that reads a source.</summary>
    public IReadOnlyList<string>? Archives { get; init; }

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
    DateTimeOffset? FirstEventAt, DateTimeOffset? LastEventAt, DateTimeOffset? FinishedAt, string? Dedupe)
{
    public static RunDto From(Run r) => new(
        r.RunId, r.Origin, r.WorkId, r.CycleId, r.AgentId, r.WorkflowId, r.Revision, r.ConfigHash, r.Status, r.RowCount,
        r.LastSeq, r.CreatedAt, r.FirstEventAt, r.LastEventAt, r.FinishedAt, r.Dedupe);
}

internal sealed record RunDetailDto(RunDto Run, JsonObject? Result);

internal sealed record RunQuery : PageQuery
{
    public string? WorkflowId { get; init; }
    public string? AgentId { get; init; }
    public string? Origin { get; init; }
    public string? CycleId { get; init; }
    public string? WorkId { get; init; }

    /// <summary>true: only runs that are going on now.</summary>
    public bool? Active { get; init; }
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
        if (r.Rule.Length > 0 && personal is { Count: > 0 })
        {
            // A rule row has its lines' text but not their fields, so there is nothing to find the personal values by.
            raw = PersonalMask.Token;
            string[] lines = [.. shownAttrs.Select(a => a.Key).Where(k => k.EndsWith("_raw", StringComparison.Ordinal))];
            foreach (string line in lines) shownAttrs[line] = PersonalMask.Token;
            masked = [.. masked, .. lines, PersonalMask.WholeRaw];
        }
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

    /// <summary>
    /// A JSON array of conditions as in <c>POST /query</c>: {"field", "op", "value" | "values" | "min", "max"}, all of which
    /// must hold. Fields are attributes or @source.
    /// </summary>
    public string? Filters { get; init; }



    /// <summary>Empty for match rows (the default); a rule's name for its rule rows, one per instance.</summary>
    public string? Rule { get; init; }

    public RowFilter ToFilter() => new()
    {
        RunId = RunId,
        Workflow = Workflow,
        Terminal = Terminal,
        Archive = Archive,
        File = File,
        From = From,
        To = To,
        Text = Text,
        Attrs = ValidObject(Attrs),
        Rule = Rule ?? "",
        Filters = RowFilters.Read(Filters),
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

/// <summary>The <c>filters</c> parameter of the row searches and rule results.</summary>
internal static class RowFilters
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow };

    /// <summary>The conditions; empty for text <see cref="Errors"/> refuses.</summary>
    public static IReadOnlyList<Fbmcp.Api.Core.Query.QueryFilter> Read(string? json) => TryRead(json, out var filters) ? filters : [];

    public static string[]? Errors(string? json)
    {
        if (!TryRead(json, out var filters)) return ["a JSON array of {field, op, value, values, min, max}"];
        if (filters.Any(f => f.Field == "@time")) return ["use from and to for the time"];
        if (filters.Any(f => f.Workflow is not null)) return ["a condition on another workflow's field is not supported here"];
        if (filters.Any(f => f is { Field: "@source", Op: "range" })) return ["@source is text; range needs a number"];
        try
        {
            Fbmcp.Api.Core.Query.QueryValidator.ValidateShape(new Fbmcp.Api.Core.Query.QueryRequest("filters", Filters: filters));
            return null;
        }
        catch (Fbmcp.Api.Core.Query.QueryRefusedException e)
        {
            return [.. e.Errors.Select(x => $"{x.Key}: {string.Join("; ", x.Value)}")];
        }
    }

    private static bool TryRead(string? json, out IReadOnlyList<Fbmcp.Api.Core.Query.QueryFilter> filters)
    {
        filters = [];
        if (string.IsNullOrWhiteSpace(json)) return true;
        try
        {
            QueryFilterDto?[]? all = JsonSerializer.Deserialize<QueryFilterDto?[]>(json, Json);
            if (all is null || all.Any(f => f is not { Field: not null, Op: not null })) return false;
            filters = [.. all.Select(f => f!.ToCore())];
            return true;
        }
        catch (JsonException)
        {
            return false;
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

    /// <summary>
    /// A JSON array of conditions as in <c>POST /query</c>: {"field", "op", "value" | "values" | "min", "max"}, all of which
    /// must hold. Fields are attributes or @source.
    /// </summary>
    public string? Filters { get; init; }

    /// <summary>The most buckets wanted (1-2000, default 200). The width is picked from a fixed ladder.</summary>
    public int? Buckets { get; init; }

    /// <summary>"terminal", "workflow", "archive" or "file"; empty for one series.</summary>
    public string? By { get; init; }

    /// <summary>The most series (1-20, default 8); the rest are added up in one series with a null key.</summary>
    public int? MaxSeries { get; init; }


    /// <summary>Empty for match rows (the default); a rule's name for its rule rows, one per instance.</summary>
    public string? Rule { get; init; }

    public RowFilter ToFilter() => new()
    {
        RunId = RunId,
        Workflow = Workflow,
        Terminal = Terminal,
        Archive = Archive,
        File = File,
        From = From,
        To = To,
        Text = Text,
        Attrs = RowQuery.ValidObject(Attrs),
        Rule = Rule ?? "",
        Filters = RowFilters.Read(Filters),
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

    /// <summary>
    /// A JSON array of conditions as in <c>POST /query</c>: {"field", "op", "value" | "values" | "min", "max"}, all of which
    /// must hold. Fields are attributes or @source.
    /// </summary>
    public string? Filters { get; init; }

    /// <summary>The attribute to read, required: letters, digits, '_', '.', '-'.</summary>
    public string? Attr { get; init; }

    /// <summary>The most buckets wanted (1-4000, default 400), usually about one per pixel.</summary>
    public int? Buckets { get; init; }

    /// <summary>Optional dimension/attribute (or <c>@source</c>) to split the series by (top 12 series returned).</summary>
    public string? By { get; init; }

    /// <summary>Empty for match rows (the default); a rule's name for its rule rows, one per instance.</summary>
    public string? Rule { get; init; }

    public RowFilter ToFilter() => new()
    {
        RunId = RunId,
        Workflow = Workflow,
        Terminal = Terminal,
        Archive = Archive,
        File = File,
        From = From,
        To = To,
        Text = Text,
        Attrs = RowQuery.ValidObject(Attrs),
        Rule = Rule ?? "",
        Filters = RowFilters.Read(Filters),
    };
}

internal sealed record NamedRowSeriesDto(
    string? Key, long Total, IReadOnlyList<long> Counts,
    IReadOnlyList<double?> Min, IReadOnlyList<double?> Max, IReadOnlyList<double?> Avg,
    IReadOnlyList<double?> Sum, IReadOnlyList<double?> First, IReadOnlyList<double?> Last);

/// <summary>
/// A numeric value per bucket: bucket i covers [start + i × bucketSeconds, start + (i + 1) × bucketSeconds).
/// Empty buckets have a count of 0 and null values.
/// </summary>
internal sealed record RowSeriesDto(
    DateTimeOffset Start, long BucketSeconds, int Buckets, long Total, IReadOnlyList<long> Counts,
    IReadOnlyList<double?> Min, IReadOnlyList<double?> Max, IReadOnlyList<double?> Avg,
    IReadOnlyList<double?> Sum, IReadOnlyList<double?> First, IReadOnlyList<double?> Last,
    IReadOnlyList<NamedRowSeriesDto>? Series = null);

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


    /// <summary>Empty for match rows (the default); a rule's name for its rule rows, one per instance.</summary>
    public string? Rule { get; init; }

    public RowFilter ToFilter() => new()
    {
        RunId = RunId,
        Workflow = Workflow,
        Terminal = Terminal,
        Archive = Archive,
        File = File,
        From = From,
        To = To,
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

/// <summary>One workflow's measure over one dimension.</summary>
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

/// <summary>One read of a dedupe workflow: its run, when it was deduped, and how many rows were stored after it.</summary>
internal sealed record ExportSideDto(string RunId, DateTimeOffset At, long Rows);

/// <summary>
/// One dimension value's measure before and after the last read. Measure "" is the row count (no means). A side is
/// null when the value had no rows then. Score: the relative change it is ranked by.
/// </summary>
internal sealed record MeasureChangeDto(
    string Dimension, string Value, string Measure, long? BeforeN, double? BeforeMean, long? AfterN, double? AfterMean, double Score);

/// <summary>The read before the last (null before a second one), the last one, and the largest changes it made.</summary>
internal sealed record MeasureChangesDto(ExportSideDto? Previous, ExportSideDto? Current, IReadOnlyList<MeasureChangeDto> Items);

/// <summary>One UTC day's measure of one dimension value as it stood then ("" day: rows without a time). Mean: null for the row count.</summary>
internal sealed record MeasureAsOfDto(string Day, string Value, long N, double Sum, double? Mean);

/// <summary>A dedupe workflow's measures as they stood at <see cref="AsOf"/>.</summary>
internal sealed record MeasuresAsOfDto(DateTimeOffset AsOf, IReadOnlyList<MeasureAsOfDto> Items);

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

/// <summary>A cohort condition on a column of the join: one of <c>values</c> and/or a number from <c>min</c> to <c>max</c> (included).</summary>
internal sealed record JoinWhereRequest
{
    /// <summary>The name of a column of the request.</summary>
    public string? Column { get; init; }

    public IReadOnlyList<string>? Values { get; init; }

    public double? Min { get; init; }

    public double? Max { get; init; }
}

/// <summary>Columns of workflows to put side by side by subject, a day range, a sort and a page.</summary>
internal sealed record JoinRequest
{
    public IReadOnlyList<JoinColumnRequest>? Columns { get; init; }

    /// <summary>
    /// Keeps only the subjects that pass every condition (at most 12). Items, totals, groups and overall then cover only
    /// them. A subject with no value in a condition's column does not pass.
    /// </summary>
    public IReadOnlyList<JoinWhereRequest>? Where { get; init; }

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

    /// <summary>The name of a dimension column: the answer then has the stats of every numeric column per value of it (<c>groups</c>) and over all subjects (<c>overall</c>).</summary>
    public string? GroupBy { get; init; }

    /// <summary>With <see cref="GroupBy"/>: a second dimension column. The answer then also has <c>cells</c>, the stats per pair of values, for a two-factor view.</summary>
    public string? GroupBy2 { get; init; }

    /// <summary>With <see cref="GroupBy"/> and a numeric <see cref="Sort"/> column: 1-100. The answer then has <c>cohort</c>, how the first this-many subjects of the sort (highest first, or lowest with desc false) spread over the groupBy values, to compare with all subjects.</summary>
    public int? Top { get; init; }

    /// <summary>Only subjects whose id contains this text, case ignored. The stats still cover every subject.</summary>
    public string? Subject { get; init; }
}

/// <summary>One subject; <see cref="Values"/> has every column by name, null when the subject has no value there.</summary>
internal sealed record JoinRowDto(string Subject, IReadOnlyDictionary<string, object?> Values);

internal sealed record JoinColumnDto(string Name, string Workflow, string Kind, string Field);

/// <summary>A workflow's subjects, and the join's subjects it has no rows for.</summary>
internal sealed record JoinWorkflowDto(string Workflow, long Subjects, long Missing);

/// <summary>Subjects of all columns' workflows, one row each. <see cref="Matched"/> subjects are in every workflow.</summary>
internal sealed record JoinDto(
    string SubjectField, IReadOnlyList<JoinColumnDto> Columns, IReadOnlyList<JoinRowDto> Items, int Page, int PageSize, int Total,
    long Matched, IReadOnlyList<JoinWorkflowDto> Workflows, IReadOnlyList<JoinGroupDto>? Groups = null, JoinGroupDto? Overall = null,
    IReadOnlyList<JoinCellDto>? Cells = null, JoinCohortDto? Cohort = null);

/// <summary>The spread of one numeric column over a group's subjects.</summary>
internal sealed record JoinStatsDto(long N, double Mean, double Median, double Min, double Max);

/// <summary>Subjects that share a dimension value (null: those without one), and the stats of each numeric column.</summary>
internal sealed record JoinGroupDto(string? Value, long Subjects, IReadOnlyDictionary<string, JoinStatsDto?> Stats);

/// <summary>How many of the top subjects have each group-by value (null: none).</summary>
internal sealed record JoinCohortGroupDto(string? Value, long Subjects);

/// <summary>The first <c>top</c> subjects of the sort, and how they spread over the groupBy values.</summary>
internal sealed record JoinCohortDto(long Subjects, IReadOnlyList<JoinCohortGroupDto> Groups);

/// <summary>Subjects that have <see cref="Value"/> in the first group-by dimension and <see cref="Value2"/> in the second (null: none), and the stats of each numeric column.</summary>
internal sealed record JoinCellDto(string? Value, string? Value2, long Subjects, IReadOnlyDictionary<string, JoinStatsDto?> Stats);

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
    bool InConfig, bool HasResults, RuleDisplayDto Display, RuleConditionDto? Condition, IReadOnlyList<string> FilterFields, bool WritesRows)
{
    public static RuleDto From(RuleInfo r) => new(
        r.Workflow, r.Name, r.Kind, r.Description, r.Within, [.. r.Steps.Select(s => new RuleStepDto(s.Name, s.Mode))], r.InConfig, r.HasResults,
        RuleDisplayDto.From(r.Display), r.Condition is { } c ? RuleConditionDto.From(c) : null, RuleResults.FilterFields(r), r.WritesRows);
}

/// <summary>An outcome in plain words. Tone is good, bad or neutral; bad ones are what alerts and reports count.</summary>
internal sealed record RuleOutcomeDto(string Label, string Tone, bool Hide);

/// <summary>Kind is sum or change (from an earlier number to a later one).</summary>
internal sealed record RuleImpactDto(string Label, string Kind, bool LastYear, string? Unit);

/// <summary>
/// How a rule is worded and drawn, with every default filled in. Layout is periods, groups, trend or change; show is always,
/// problems or never. caseIsProblem: a finished case is itself the problem (an outage), so its count and length matter, not a share.
/// </summary>
internal sealed record RuleDisplayDto(
    string Question, string CaseOne, string CaseMany, IReadOnlyDictionary<string, RuleOutcomeDto> Outcomes, string? SplitBy,
    RuleImpactDto? Impact, string Layout, string Show, long? MinLengthMs, bool CaseIsProblem)
{
    public static RuleDisplayDto From(RuleDisplay d) => new(
        d.Question, d.CaseOne, d.CaseMany, d.Outcomes.ToDictionary(o => o.Key, o => new RuleOutcomeDto(o.Value.Label, o.Value.Tone, o.Value.Hide)),
        d.SplitBy, d.Impact is { } i ? new RuleImpactDto(i.Label, i.Change ? "change" : "sum", i.LastYear, i.Unit) : null,
        d.Layout, d.Show, d.MinLengthMs, d.CaseIsProblem);
}

internal sealed record RuleLimitDto(string Op, double Value, string CompareTo);

/// <summary>What a condition rule watches: its cases are the stretches of buckets past the start limit.</summary>
internal sealed record RuleConditionDto(string? Field, string Agg, string? By, string Bucket, RuleLimitDto Start, RuleLimitDto? End, int MinBuckets)
{
    public static RuleConditionDto From(ConditionSpec c) => new(c.Field, c.Agg, c.By, c.Bucket, Limit(c.Start), c.End is { } e ? Limit(e) : null, c.MinBuckets);

    private static RuleLimitDto Limit(ConditionLimit l) => new(l.Below ? "below" : "above", l.Value, l.CompareTo);
}

internal sealed record RuleResultQuery
{
    /// <summary>One workflow id, required.</summary>
    public string? Workflow { get; init; }

    /// <summary>The rule's name, required.</summary>
    public string? Rule { get; init; }

    /// <summary>Event time. A case counts when it touches the range. Default: everything.</summary>
    public DateTimeOffset? From { get; init; }

    public DateTimeOffset? To { get; init; }
    public string? Terminal { get; init; }

    /// <summary>Conditions as on <c>/rows</c>, on the rule's <c>filterFields</c>.</summary>
    public string? Filters { get; init; }

    /// <summary>The most cases listed, longest first (1-500, default 200). The numbers always cover all of them.</summary>
    public int? Items { get; init; }

    /// <summary>The most groups (1-200, default 50).</summary>
    public int? Groups { get; init; }

    public RuleResultFilter ToFilter() => new(From, To, Terminal, RowFilters.Read(Filters), Items ?? 200, Groups ?? 50);
}

/// <summary>A condition rule to try on the stored rows before it is saved: an entry of the workflow config's rules.conditions.</summary>
internal sealed record RulePreviewRequest(string Workflow, JsonObject Condition, DateTimeOffset? From = null, DateTimeOffset? To = null);

internal sealed record RulePreviewDto(RuleDto Rule, RuleResultDto Result);

/// <summary>
/// The impact over the cases that have one. Below: how many are under zero. MedianPct (0.1 is +10%) is for a change;
/// before is the same dates last year, given only when every case has them.
/// </summary>
internal sealed record RuleImpactStatsDto(long Count, double Sum, double? Median, double? MedianPct, long Below, double? Before);

/// <summary>
/// totalMs is how long the cases lasted inside the range, badMs those that are a problem, watchedMs the time there is data
/// for: totalMs / watchedMs is the share of time. Condition rules also give caseBuckets of watchedBuckets, the days (or
/// hours, months) in a case out of those with data.
/// </summary>
internal sealed record RuleGroupDto(
    string? Key, long Cases, IReadOnlyDictionary<string, long> Outcomes, long TotalMs, long BadMs, long? MedianMs, long? MaxMs,
    long? WatchedMs, long? CaseBuckets, long? WatchedBuckets, RuleImpactStatsDto? Impact)
{
    public static RuleGroupDto From(RuleGroup g) => new(g.Key, g.Cases, g.Outcomes, g.TotalMs, g.BadMs, g.MedianMs, g.MaxMs, g.WatchedMs,
        g.CaseBuckets, g.WatchedBuckets, g.Impact is { } i ? new RuleImpactStatsDto(i.Count, i.Sum, i.Median, i.MedianPct, i.Below, i.Before) : null);
}

/// <summary>Cases that start in one step, and how long any case lasted inside it.</summary>
internal sealed record RuleTrendPointDto(
    DateTimeOffset Start, long Cases, IReadOnlyDictionary<string, long> Outcomes, long TotalMs, double? MedianMs, double? Impact);

/// <summary>
/// One case. durationMs is null when it never ended, and the length so far when the outcome is open. missing: steps inside it
/// without data. rowId: the stored rule row of an event rule. impactFrom: the earlier number of a change, or last year's sum.
/// </summary>
internal sealed record RuleCaseDto(
    DateTimeOffset Start, DateTimeOffset? End, long? DurationMs, string Outcome, string? Group, string? Terminal, long? RowId,
    double? Impact, double? ImpactFrom, int? Buckets, int Missing, double? Worst, IReadOnlyDictionary<string, string?> Values);

/// <summary>A rule's section in one answer: everything, per group, over time, and the longest cases. trendBucket is hour, day, week, month or year.</summary>
internal sealed record RuleResultDto(
    DateTimeOffset? From, DateTimeOffset? To, RuleGroupDto Total, IReadOnlyList<RuleGroupDto> Groups, int GroupCount, string TrendBucket,
    IReadOnlyList<RuleTrendPointDto> Trend, IReadOnlyList<RuleCaseDto> Items)
{
    public static RuleResultDto Of(RuleResult r) => new(
        r.From, r.To, RuleGroupDto.From(r.Total), [.. r.Groups.Select(RuleGroupDto.From)], r.GroupCount, r.TrendBucket,
        [.. r.Trend.Select(t => new RuleTrendPointDto(t.Start, t.Cases, t.Outcomes, t.TotalMs, t.MedianMs, t.Impact))],
        [.. r.Items.Select(c => new RuleCaseDto(c.Start, c.End, c.DurationMs, c.Outcome, c.Group, c.Terminal, c.RowId, c.Impact, c.ImpactFrom,
            c.Buckets, c.Missing, c.Worst, c.Values))]);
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

    /// <summary>completed, failed, timeout, abandoned or open.</summary>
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

/// <summary>
/// Whether the record of what users changed is as it was written. Keep the number and the seal of the newest entry elsewhere:
/// they show when the newest entries go missing.
/// </summary>
internal sealed record ActivityCheckDto(bool Ok, long Entries, long Last, string Seal, long? ProblemAt, string? Problem);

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

/// <summary>The user's workflow groups, in order, and the ETag to send back as If-Match.</summary>
internal sealed record WorkflowGroupsDto(IReadOnlyList<Fbmcp.Api.Core.WorkflowGroups.WorkflowGroup> Groups, string ETag);

/// <summary>
/// All of the user's workflow groups, replacing the saved ones (empty: none). At most 50, each with a name
/// (1-40 characters, unique ignoring case) and 2-20 workflow ids.
/// </summary>
internal sealed record SaveWorkflowGroupsRequest(IReadOnlyList<Fbmcp.Api.Core.WorkflowGroups.WorkflowGroup>? Groups);

/// <summary>The user's saved filters, in order, and the ETag to send back as If-Match.</summary>
internal sealed record SavedFiltersDto(IReadOnlyList<Fbmcp.Api.Core.SavedFilters.SavedFilter> Filters, string ETag);

/// <summary>All of the user's saved filters, replacing the stored ones (empty: none). At most 50, each with a unique name of 1-40 characters.</summary>
internal sealed record SaveSavedFiltersRequest(IReadOnlyList<Fbmcp.Api.Core.SavedFilters.SavedFilter>? Filters);

/// <summary>The portal-wide detection settings: the stored overrides, every default, and the ETag to send back as If-Match.</summary>
internal sealed record DetectionSettingsDto(IReadOnlyDictionary<string, double> Values, IReadOnlyDictionary<string, double> Defaults, string ETag);

/// <summary>The overrides, replacing the stored ones (empty: all defaults). Names and ranges: see the defaults the GET answers.</summary>
internal sealed record SaveDetectionSettingsRequest(System.Text.Json.Nodes.JsonObject? Values);

internal sealed record OverviewDayDto(DateOnly Day, long Matched);

internal sealed record OverviewTerminalDto(string Terminal, long Count);

/// <summary>One rule's cases in one window; failures are the ones its display calls bad, badMs how long they lasted, timed the cases with a duration.</summary>
internal sealed record OverviewRuleWindowDto(long Count, long Completed, long Failures, long Failed, long Timed, long? P95, long BadMs);

internal sealed record OverviewRuleDto(string Rule, string? Kind, OverviewRuleWindowDto Last24h, OverviewRuleWindowDto Baseline, RuleDisplayDto Display);

internal sealed record OverviewWorkflowDto(
    string Workflow, string? Description, IReadOnlyList<OverviewDayDto> Days, DateTimeOffset? LastTs, long Last24h,
    IReadOnlyList<OverviewTerminalDto> Terminals24h, IReadOnlyList<OverviewTerminalDto> TerminalBaseline, IReadOnlyList<OverviewRuleDto> Rules,
    JsonObject? Thresholds)
{
    public static OverviewWorkflowDto From(OverviewWorkflow w) => new(
        w.Workflow, w.Description, [.. w.Days.Select(d => new OverviewDayDto(d.Day, d.Matched))], w.LastTs, w.Last24h,
        [.. w.Terminals24h.Select(t => new OverviewTerminalDto(t.Terminal, t.Count))],
        [.. w.TerminalBaseline.Select(t => new OverviewTerminalDto(t.Terminal, t.Count))],
        [.. w.Rules.Select(r => new OverviewRuleDto(r.Rule, r.Kind, Window(r.Last24h), Window(r.Baseline), RuleDisplayDto.From(r.Display)))],
        WorkflowDto.ParseThresholds(w.Thresholds));

    private static OverviewRuleWindowDto Window(OverviewRuleWindow w) => new(w.Count, w.Completed, w.Failures, w.Failed, w.Timed, w.P95, w.BadMs);
}

/// <summary>Every workflow's numbers for the Overview: the last 24 hours before <c>at</c> against the baseline days.</summary>
internal sealed record OverviewDto(DateTimeOffset At, int BaselineDays, IReadOnlyList<OverviewWorkflowDto> Workflows);

internal sealed record QueryFilterDto(
    string Field,
    string Op,
    string? Value = null,
    IReadOnlyList<string>? Values = null,
    double? Min = null,
    double? Max = null,
    string? Workflow = null)
{
    public Fbmcp.Api.Core.Query.QueryFilter ToCore() => new(Field, Op, Value, Values, Min, Max, Workflow);
}

internal sealed record QueryGroupByDto(string Field, string? Bucket = null, string? Workflow = null)
{
    public Fbmcp.Api.Core.Query.QueryGroupBy ToCore() => new(Field, Workflow, Bucket);
}

internal sealed record QueryMetricDto(string Agg, string? Field = null, string? Alias = null)
{
    public Fbmcp.Api.Core.Query.QueryMetric ToCore() => new(Field, Agg, Alias);
}

internal sealed record QueryTimeDto(DateTimeOffset? From = null, DateTimeOffset? To = null, string? Bucket = null)
{
    public Fbmcp.Api.Core.Query.QueryTime ToCore() => new(From, To, Bucket);
}

internal sealed record QueryTopDto(int Limit, string Metric, bool Desc = true)
{
    public Fbmcp.Api.Core.Query.QueryTop ToCore() => new(Limit, Metric, Desc);
}

/// <summary>Unified multi-dimensional analytical query request against a workflow's segments and rollups.</summary>
internal sealed record QueryRequestDto(
    string Workflow,
    IReadOnlyList<string>? Workflows = null,
    QueryTimeDto? Time = null,
    IReadOnlyList<QueryFilterDto>? Filters = null,
    IReadOnlyList<QueryGroupByDto>? GroupBy = null,
    IReadOnlyList<QueryMetricDto>? Metrics = null,
    string? SortBy = null,
    bool Desc = true,
    int Page = 1,
    int PageSize = 50,
    QueryTopDto? Top = null)
{
    public Fbmcp.Api.Core.Query.QueryRequest ToCore() => new(
        Workflow,
        Workflows,
        Time?.ToCore(),
        Filters?.Select(f => f.ToCore()).ToArray(),
        GroupBy?.Select(g => g.ToCore()).ToArray(),
        Metrics?.Select(m => m.ToCore()).ToArray(),
        SortBy,
        Desc,
        Page,
        PageSize,
        Top?.ToCore());
}

internal sealed record QueryResultRowDto(
    IReadOnlyList<string?> Keys,
    IReadOnlyDictionary<string, double?> Values,
    long Count);

internal sealed record QueryCohortGroupDto(string? Value, long Count);

internal sealed record QueryCohortResultDto(long Entities, IReadOnlyList<QueryCohortGroupDto> Groups);

/// <summary>Grouped multi-dimensional query response with overall aggregates and execution metadata.</summary>
internal sealed record QueryResponseDto(
    IReadOnlyList<string> GroupColumns,
    IReadOnlyList<string> MetricColumns,
    IReadOnlyList<QueryResultRowDto> Rows,
    IReadOnlyDictionary<string, double?> Overall,
    long TotalRows,
    int TotalGroups,
    int Page,
    int PageSize,
    string Engine,
    long ElapsedMs,
    QueryCohortResultDto? Cohort = null)
{
    public static QueryResponseDto From(Fbmcp.Api.Core.Query.QueryResponse r) => new(
        r.GroupColumns,
        r.MetricColumns,
        [.. r.Rows.Select(x => new QueryResultRowDto(x.Keys, x.Values, x.Count))],
        r.Overall,
        r.TotalRows,
        r.TotalGroups,
        r.Page,
        r.PageSize,
        r.Engine,
        r.ElapsedMs,
        r.Cohort is { } c
            ? new QueryCohortResultDto(c.Entities, [.. c.Groups.Select(g => new QueryCohortGroupDto(g.Value, g.Count))])
            : null);
}

internal sealed record PortalUploadStatusDto(bool Available, string? Reason, long MaxUploadBytes, int MaxFiles);

internal sealed record PortalUploadResponseDto(string RunId, string WorkflowId, int FileCount, long TotalBytes);

/// <summary>
/// One vertical's added instructions for the assistant. Starters is null while the shipped starter questions apply.
/// Send eTag as If-Match when you save; version 0 means it was never saved.
/// </summary>
internal sealed record AssistantPromptDto(
    string Preset, string Instructions, IReadOnlyList<string>? Starters, string ETag, int Version, string UpdatedBy, DateTimeOffset? UpdatedAt)
{
    public static AssistantPromptDto From(Fbmcp.Api.Core.Assistant.AssistantPromptDocument d) =>
        new(d.Preset, d.Instructions, d.Starters, d.ETag, d.Version, d.UpdatedBy, d.UpdatedAt);
}

/// <summary>A vertical's instructions (at most 2,000 characters) and starter questions (null: the shipped ones).</summary>
internal sealed record SaveAssistantPromptRequest(string? Instructions, IReadOnlyList<string?>? Starters);

/// <summary>
/// The tokens the assistant may use in a UTC month, all users together, and those used so far. ReservedTokens is the part
/// of the used ones that is set aside for answers being written, or for answers whose use never arrived.
/// </summary>
internal sealed record AssistantBudgetDto(long MonthlyTokens, long UsedTokens, long ReservedTokens, string UpdatedBy, DateTimeOffset? UpdatedAt)
{
    public static AssistantBudgetDto From(Fbmcp.Api.Core.Assistant.AssistantBudget b) => new(b.MonthlyTokens, b.UsedTokens, b.ReservedTokens, b.UpdatedBy, b.UpdatedAt);
}

internal sealed record SaveAssistantBudgetRequest(long? MonthlyTokens);

/// <summary>A report in the list, without its blocks. Mine is false for another user's report shared with everyone, which is read-only.</summary>
internal sealed record ReportDocumentSummaryDto(
    Guid Id, string Title, string? Preset, string Status, Fbmcp.Api.Core.Dashboards.DashboardVisibility Visibility, bool Mine,
    string OwnerName, int Blocks, DateTimeOffset UpdatedAt, DateTimeOffset? From, DateTimeOffset? To, AutomaticReportDto? Automatic)
{
    public static ReportDocumentSummaryDto Of(Fbmcp.Api.Core.ReportDocuments.ReportListItem r, string userId) =>
        new(r.Id, r.Title, r.Preset, r.Status, r.Visibility, r.OwnerId == userId, r.OwnerName, r.Blocks, r.UpdatedAt, r.From, r.To,
            AutomaticReportDto.Of(r.Automatic));
}

/// <summary>
/// Only on a report that was made by itself. <c>Cadence</c> is daily, weekly or
/// monthly. <c>NewerData</c>: data of its days arrived after it was made. <c>Ai</c> says where the AI summary stands:
/// pending, added, off, failed or never; <c>AiNote</c> says why there is none.
/// </summary>
internal sealed record AutomaticReportDto(
    string Workspace, string Cadence, DateTimeOffset ProducedAt, bool NoData, bool NewerData, string Ai, string? AiNote)
{
    public static AutomaticReportDto? Of(Fbmcp.Api.Core.ReportDocuments.AutomaticReport? a) =>
        a is null ? null : new(a.Workspace, a.Cadence, a.ProducedAt, a.NoData, a.NewerData, a.Ai, a.AiNote);
}

/// <summary>
/// One workspace's daily, weekly or monthly automatic report. <c>UseAi</c>: add an AI summary when AI mode is on.
/// <c>UpdatedBy</c> is empty while the defaults apply; <c>NewestData</c> is the workspace's newest event.
/// </summary>
internal sealed record ReportScheduleDto(
    string Preset, string Workspace, string Cadence, bool Enabled, bool UseAi, string UpdatedBy, DateTimeOffset? UpdatedAt, DateTimeOffset? NewestData)
{
    public static ReportScheduleDto Of(Fbmcp.Api.Core.AutoReports.ReportScheduleModel s) =>
        new(s.Preset, s.Workspace, s.Cadence, s.Enabled, s.UseAi, s.UpdatedBy, s.UpdatedAt, s.NewestData);
}

/// <summary>Which schedule, and its settings.</summary>
internal sealed record SaveReportScheduleRequest(string? Preset, string? Workspace, string? Cadence, bool Enabled, bool UseAi);

/// <summary>Which report to make: a schedule and any day of the period. Without a day, the last period with data that is over.</summary>
internal sealed record ProduceReportRequest(string? Preset, string? Workspace, string? Cadence, DateOnly? Day = null);

/// <summary>A whole report. Send its eTag as If-Match when you save it.</summary>
internal sealed record ReportDocumentDto(
    Guid Id, string Title, string? Preset, string? Range, DateTimeOffset? From, DateTimeOffset? To,
    IReadOnlyList<Fbmcp.Api.Core.ReportDocuments.ReportBlock> Blocks, string Status, DateTimeOffset? FinalizedAt,
    Fbmcp.Api.Core.Dashboards.DashboardVisibility Visibility, bool Mine, string OwnerName, string ETag, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
    AutomaticReportDto? Automatic)
{
    public static ReportDocumentDto Of(Fbmcp.Api.Core.ReportDocuments.ReportDocumentModel r, string userId) =>
        new(r.Id, r.Title, r.Preset, r.Range, r.From, r.To, r.Blocks, r.Status, r.FinalizedAt, r.Visibility, r.OwnerId == userId,
            r.OwnerName, r.ETag, r.CreatedAt, r.UpdatedAt, AutomaticReportDto.Of(r.Automatic));
}

/// <summary>
/// The whole report: a title (1-120 characters), an optional vertical, a range (or from and to, or neither), at most
/// 200 blocks, the status ("draft" or "final"; a final report keeps its charts' snapshots) and who may read it.
/// </summary>
internal sealed record SaveReportDocumentRequest(
    string? Title, string? Preset = null, string? Range = null, DateTimeOffset? From = null, DateTimeOffset? To = null,
    IReadOnlyList<Fbmcp.Api.Core.ReportDocuments.ReportBlock?>? Blocks = null, string? Status = null,
    Fbmcp.Api.Core.Dashboards.DashboardVisibility? Visibility = null)
{
    public Fbmcp.Api.Core.ReportDocuments.ReportInput ToInput() => new(Title, Preset, Range, From, To, Blocks, Status, Visibility);
}

/// <summary>The cursor and read lease of a workflow that reads a source.</summary>
internal sealed record SourceStateDto
{
    public required string WorkflowId { get; init; }

    /// <summary>What the source read when the cursor was stored; a changed source starts from the beginning.</summary>
    public string? Fingerprint { get; init; }

    /// <summary>The library's opaque cursor token; null: the next read starts from the beginning.</summary>
    public string? Cursor { get; init; }

    public string? CursorRunId { get; init; }
    public string? CursorAgentId { get; init; }
    public DateTimeOffset? SavedAt { get; init; }

    /// <summary>The agent reading the source now, while its lease lasts.</summary>
    public string? LeaseAgentId { get; init; }

    public string? LeaseRunId { get; init; }
    public DateTimeOffset? LeaseUntil { get; init; }

    internal static SourceStateDto From(Fbmcp.Api.Core.Runs.SourceState s) => new()
    {
        WorkflowId = s.WorkflowId,
        Fingerprint = s.Fingerprint,
        Cursor = s.Cursor,
        CursorRunId = s.CursorRunId,
        CursorAgentId = s.CursorAgentId,
        SavedAt = s.SavedAt,
        LeaseAgentId = s.LeaseAgentId,
        LeaseRunId = s.LeaseRunId,
        LeaseUntil = s.LeaseUntil,
    };
}

/// <summary>One agency of a market: its listings online at its latest read.</summary>
internal sealed record HomeAgencyDto(string Workflow, string Name, int Listings, DateOnly? Day);

/// <summary>
/// The pairs of a market. Joined: the matching called them the same; of those, how many nobody has checked and what people
/// answered. Refused: a link that breaks a rule and is not followed.
/// </summary>
internal sealed record HomePairCountsDto(int Joined, int JoinedOpen, int JoinedSame, int JoinedDifferent, int JoinedUnsure, int PossibleOpen, int Answered, int Refused);

/// <summary>
/// The homes of one currency: their listings online now, the homes they are, and the homes that several of them share.
/// Other listings are of plots, shops, offices and whole buildings.
/// </summary>
internal sealed record HomeMarketDto(string Market, int Listings, int Homes, int SharedHomes, int OtherListings, IReadOnlyList<HomeAgencyDto> Agencies,
    HomePairCountsDto Pairs, bool Waiting, DateTimeOffset? MatchedAt, string? Note);

/// <summary>Homes with one value of the grouping, each counted once. The price quartiles are of the homes that show a price; the rate is per m² or sq ft.</summary>
internal sealed record HomeTotalDto(string Value, int Homes, int Listings, int Priced, double? P25, double? Median, double? P75, double? MedianRate);

internal sealed record HomeTotalsDto(IReadOnlyList<HomeTotalDto> Items, HomeTotalDto All);

/// <summary>An area of a city. Without a position it has no place on the map.</summary>
internal sealed record HomePlaceDto(string Id, string Name, IReadOnlyList<string> Also, double? Lat, double? Lon);

/// <summary>A city with its areas and its coast, as lines of [longitude, latitude]. Kinds says which prices there are: sale, rent. Asking: the prices are what homes are offered for now, not what they went for.</summary>
internal sealed record HomeCityDto(string Id, string Name, string Currency, string Credit, bool Asking, IReadOnlyList<string> Kinds,
    IReadOnlyList<IReadOnlyList<double[]>> Outline, IReadOnlyList<HomePlaceDto> Places);

/// <summary>
/// The homes sold or rented in an area in the 12 months. The rate is per m²; a rent is for a year. Change is the rate against
/// the 12 months before, as a share. PlaceId is missing for an area the place list does not have.
/// </summary>
internal sealed record HomeAreaDto(string? PlaceId, string Name, long Homes, double? Median, double? Rate, double? Change);

internal sealed record HomeAreasDto(string City, string Currency, DateOnly? From, DateOnly? To, IReadOnlyList<HomeAreaDto> Areas);

/// <summary>
/// A home to compare: only where it is and what it is. Type is apartment or house, the size is in m², and Since is the day it
/// was bought.
/// </summary>
internal sealed record CompareHomeRequest(string PlaceId, string Type, int? Bedrooms = null, double? Size = null, DateOnly? Since = null);

/// <summary>
/// What similar homes went for in the 12 months. Level is size (same area, type, bedrooms and about the same size), bedrooms,
/// type (same area and type) or city (the same kind of home anywhere in the city).
/// </summary>
internal sealed record SimilarHomesDto(string Level, long Homes, double? P25, double? Median, double? P75, double? RateP25, double? MedianRate, double? RateP75,
    DateOnly From, DateOnly To);

/// <summary>The middle price per m² of the area around the day it was bought, and now.</summary>
internal sealed record HomeRateChangeDto(double Then, double Now, long HomesThen, long HomesNow);

internal sealed record HomeComparisonDto(string PlaceId, string Place, string City, string Currency, string Credit, bool Asking, SimilarHomesDto? Sale, SimilarHomesDto? Rent, HomeRateChangeDto? Since);

/// <summary>One advert, with the facts as its agency writes them. Home is the number of its home.</summary>
internal sealed record HomeAdvertDto(string Workflow, string Agency, string ListingId, DateOnly FirstDay, DateOnly LastDay, bool Online, long Home,
    System.Text.Json.Nodes.JsonObject Facts);

/// <summary>Two adverts that may be one home. Answer is same, different, unsure or missing.</summary>
internal sealed record HomePairDto(HomeAdvertDto A, HomeAdvertDto B, DateTimeOffset? JoinedAt, double? Probability, string? Caution,
    string? Answer, string? AnsweredBy, DateTimeOffset? AnsweredAt, bool Refused);

internal sealed record HomePairPageDto(IReadOnlyList<HomePairDto> Items, int Total);

internal sealed record HomeAdvertRef(string Workflow, string ListingId);

/// <summary>The answer about two adverts: same, different, unsure, or null to take it back.</summary>
internal sealed record AnswerHomePairRequest(HomeAdvertRef A, HomeAdvertRef B, string? Answer);
