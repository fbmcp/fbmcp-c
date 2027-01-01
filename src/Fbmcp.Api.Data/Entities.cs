// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

// The database tables. JSON columns are strings mapped to jsonb, so the
// services decide how to read and write them. Times are always UTC.

namespace Fbmcp.Api.Data;

public sealed class Workflow
{
    public string Id { get; set; } = "";
    public long LatestRevision { get; set; }
    public string? Description { get; set; }

    /// <summary>jsonb object of the Overview's attention thresholds this workflow overrides, or null.</summary>
    public string? Thresholds { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class WorkflowRevision
{
    public string WorkflowId { get; set; } = "";
    public long Revision { get; set; }

    /// <summary>jsonb.</summary>
    public string Config { get; set; } = "{}";

    public string? Hash { get; set; }
    public int? SchemaVersion { get; set; }

    /// <summary>jsonb array of strings, or null.</summary>
    public string? Warnings { get; set; }

    public string Source { get; set; } = RevisionSources.Portal;
    public string? AgentId { get; set; }
    public string UpdatedBy { get; set; } = "";
    public string? UserId { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public static class RevisionSources
{
    public const string Agent = "agent";
    public const string Portal = "portal";
}

public sealed class Agent
{
    public string Id { get; set; } = "";
    public string? DisplayName { get; set; }
    public string? SessionId { get; set; }
    public string? Host { get; set; }
    public string? FbmcpVersion { get; set; }

    /// <summary>jsonb.</summary>
    public string? NativeVersions { get; set; }

    public List<string> Workflows { get; set; } = [];
    public int? MaxConcurrentRuns { get; set; }
    public DateTimeOffset? RegisteredAt { get; set; }
    public DateTimeOffset? LastSeenAt { get; set; }
    public bool Disabled { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";

    /// <summary>jsonb: the agent's license status for fbmcp-w, fbme, fbmp and fbmdr, as sent at registration.</summary>
    public string? Licenses { get; set; }
}

public sealed class AgentCredential
{
    public Guid Id { get; set; }
    public string AgentId { get; set; } = "";
    public string Name { get; set; } = "";
    public byte[] TokenHash { get; set; } = [];
    public string TokenPrefix { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public DateTimeOffset? LastUsedAt { get; set; }
}

public sealed class WorkItem
{
    public string WorkId { get; set; } = "";
    public string WorkflowId { get; set; } = "";
    public long? Revision { get; set; }
    public List<string> Archives { get; set; } = [];

    /// <summary>"path=value" overrides. May hold secrets: never logged.</summary>
    public List<string> Sets { get; set; } = [];

    public string? TargetAgentId { get; set; }
    public string RequestedBy { get; set; } = "";
    public string? RequestedByUserId { get; set; }
    public string? RequestId { get; set; }
    public string Status { get; set; } = WorkStatus.Pending;
    public string? OfferedTo { get; set; }
    public DateTimeOffset? OfferedUntil { get; set; }
    public string? ClaimedBy { get; set; }
    public string? LeaseId { get; set; }
    public DateTimeOffset? LeaseExpiresAt { get; set; }
    public bool CancelRequested { get; set; }
    public int Attempts { get; set; }
    public int MaxAttempts { get; set; }
    public string? RunId { get; set; }
    public string? ResultStatus { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ClaimedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>PostgreSQL's xmin, the concurrency token.</summary>
    public uint Version { get; set; }
}

public static class WorkStatus
{
    public const string Pending = "pending";
    public const string Claimed = "claimed";
    public const string Finished = "finished";
    public const string Cancelled = "cancelled";
    public const string Abandoned = "abandoned";

    public static readonly IReadOnlyList<string> All = [Pending, Claimed, Finished, Cancelled, Abandoned];
}

public sealed class Run
{
    public string RunId { get; set; } = "";
    public string Origin { get; set; } = RunOrigins.Work;
    public string? WorkId { get; set; }
    public string? CycleId { get; set; }
    public string AgentId { get; set; } = "";
    public string WorkflowId { get; set; } = "";
    public long? Revision { get; set; }
    public string? ConfigHash { get; set; }
    public long RowCount { get; set; }
    public string Status { get; set; } = RunStatus.Running;
    public long LastSeq { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? FirstEventAt { get; set; }
    public DateTimeOffset? LastEventAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }

    /// <summary>jsonb: the run.result data.</summary>
    public string? Result { get; set; }

    /// <summary>
    /// A run of a dedupe workflow: null while it runs, then one of <see cref="DedupeStates"/>.
    /// Always null for other workflows.
    /// </summary>
    public string? Dedupe { get; set; }

    /// <summary>When <see cref="Dedupe"/> last changed.</summary>
    public DateTimeOffset? DedupeAt { get; set; }
}

/// <summary>Where a run of a dedupe workflow stands.</summary>
public static class DedupeStates
{
    /// <summary>The run ended well; fbmcp-c has yet to drop its repeated rows and recompute the totals.</summary>
    public const string Pending = "pending";

    /// <summary>Its rows are deduplicated, older versions of its keys moved to the history, and the totals recomputed.</summary>
    public const string Done = "done";

    /// <summary>The run failed or was cancelled: its data was deleted, so the next read stores those rows again.</summary>
    public const string Dropped = "dropped";
}

public static class RunOrigins
{
    public const string Work = "work";
    public const string Cycle = "cycle";
    public const string Local = "local";
}

public static class RunStatus
{
    public const string Running = "running";
    public const string Unknown = "unknown";
}

public sealed class RunEvent
{
    public string RunId { get; set; } = "";
    public long Seq { get; set; }
    public string Type { get; set; } = "";
    public DateTimeOffset Time { get; set; }

    /// <summary>jsonb.</summary>
    public string Data { get; set; } = "{}";

    public DateTimeOffset ReceivedAt { get; set; }
}

/// <summary>One filtered detail row, as read back from its segment. Not a table.</summary>
public sealed class ReportRow
{
    public long Id { get; set; }

    /// <summary>'' for a match row; the rule's name for a rule row.</summary>
    public string Rule { get; set; } = "";
    public DateTimeOffset ReceivedAt { get; set; }
    public string RunId { get; set; } = "";
    public long Request { get; set; }
    public string Instance { get; set; } = "";
    public string CycleId { get; set; } = "";
    public string BackupDir { get; set; } = "";
    public string Workflow { get; set; } = "";
    public long? WorkflowRevision { get; set; }
    public string ConfigHash { get; set; } = "";
    public string Terminal { get; set; } = "";
    public string Archive { get; set; } = "";
    public string File { get; set; } = "";
    public long Line { get; set; }
    public string Raw { get; set; } = "";
    public string InnerArchive { get; set; } = "";
    public long? EventTs { get; set; }

    /// <summary>From <see cref="EventTs"/>.</summary>
    public DateTimeOffset? Ts { get; set; }

    public string? EventDate { get; set; }
    public string? EventTime { get; set; }

    /// <summary>jsonb.</summary>
    public string Attrs { get; set; } = "{}";

}

public sealed class RunSummary
{
    public string RunId { get; set; } = "";
    public string GroupKey { get; set; } = "";

    /// <summary>jsonb.</summary>
    public string GroupValues { get; set; } = "{}";

    public string? Terminal { get; set; }
    public string Workflow { get; set; } = "";
    public long? WorkflowRevision { get; set; }
    public string ConfigHash { get; set; } = "";
    public string Instance { get; set; } = "";
    public string CycleId { get; set; } = "";
    public long Matched { get; set; }
    public DateTimeOffset? FirstTs { get; set; }
    public DateTimeOffset? LastTs { get; set; }
    public string Source { get; set; } = SummarySources.Result;
    public DateTimeOffset ReceivedAt { get; set; }
}

public static class SummarySources
{
    public const string Result = "result";
    public const string Reporter = "reporter";
}

/// <summary>One category count: how many rows of a run matched a category value on a UTC day.</summary>
public sealed class RunCategory
{
    public string RunId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Value { get; set; } = "";
    public string Day { get; set; } = "";
    public string Workflow { get; set; } = "";
    public long? WorkflowRevision { get; set; }
    public string ConfigHash { get; set; } = "";
    public string Instance { get; set; } = "";
    public string CycleId { get; set; } = "";
    public long Matched { get; set; }
    public DateTimeOffset? FirstTs { get; set; }
    public DateTimeOffset? LastTs { get; set; }
    public string Source { get; set; } = CategorySources.Result;
    public DateTimeOffset ReceivedAt { get; set; }
}

/// <summary>
/// One measure of one group of a run: rows of a UTC day ("" without a time) with one value
/// of one dimension ("" and "" for every row). Measure "" is the row count. fbmcp-w may send a group more than once; the
/// counts add up and the sketches merge.
/// </summary>
public sealed class RunMeasure
{
    public string RunId { get; set; } = "";
    public string Day { get; set; } = "";
    public string Dimension { get; set; } = "";
    public string Value { get; set; } = "";
    public string Measure { get; set; } = "";
    public string Workflow { get; set; } = "";
    public long N { get; set; }
    public long Invalid { get; set; }
    public double Sum { get; set; }
    public double? Min { get; set; }
    public double? Max { get; set; }

    /// <summary>The value sketch as JSON (MeasureSketch), or null for the row count.</summary>
    public string? Sketch { get; set; }

    public DateTimeOffset ReceivedAt { get; set; }
}

/// <summary>Materialized subject-to-dimension mapping per run, eliminating segment scans during cross-workflow joins.</summary>
public sealed class RunSubjectDim
{
    public string RunId { get; set; } = "";
    public string Workflow { get; set; } = "";
    public string Subject { get; set; } = "";
    public string Dimension { get; set; } = "";
    public string Value { get; set; } = "";
    public long N { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }
}

public static class CategorySources
{
    public const string Result = "result";
    public const string Reporter = "reporter";
}

/// <summary>
/// One rule's instances with one outcome, on one terminal and UTC day, in one run. Durations
/// are whole milliseconds over the instances that have one; <see cref="Sketch"/> is their histogram, for percentiles.
/// </summary>
public sealed class RunRuleSummary
{
    public string RunId { get; set; } = "";
    public string Rule { get; set; } = "";
    public string Outcome { get; set; } = "";
    public string Terminal { get; set; } = "";
    public string Day { get; set; } = "";
    public string Workflow { get; set; } = "";
    public long? WorkflowRevision { get; set; }
    public string ConfigHash { get; set; } = "";
    public string Instance { get; set; } = "";
    public string CycleId { get; set; } = "";
    public long Count { get; set; }
    public long DurCount { get; set; }
    public long DurSumMs { get; set; }
    public long? DurMinMs { get; set; }
    public long? DurMaxMs { get; set; }

    /// <summary>jsonb {"b":[…],"n":[…]}, or null without durations.</summary>
    public string? Sketch { get; set; }

    public DateTimeOffset? FirstTs { get; set; }
    public DateTimeOffset? LastTs { get; set; }
    public string Source { get; set; } = SummarySources.Result;
    public DateTimeOffset ReceivedAt { get; set; }
}

/// <summary>How a rule instance ended (fbmcp-w's RuleOutcome).</summary>
public static class RuleOutcomes
{
    public const string Completed = "completed";
    public const string Failed = "failed";
    public const string Timeout = "timeout";
    public const string Abandoned = "abandoned";

    /// <summary>The data ended before the instance did (fbmcp-w's <c>reportOpen</c>): it lasted at least <c>open_ms</c>.</summary>
    public const string Open = "open";

    public static IReadOnlyList<string> All { get; } = [Completed, Failed, Timeout, Abandoned, Open];
}

public sealed class IngestRequest
{
    public string RunId { get; set; } = "";
    public string Kind { get; set; } = "";
    public long Request { get; set; }
    public int RowCount { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }
}

public static class IngestKinds
{
    public const string Rows = "rows";
    public const string Summaries = "summaries";
    public const string Categories = "categories";
    public const string Segments = "segments";
    public const string Rules = "rules";
    public const string RuleSegments = "rule_segments";
    public const string Measures = "measures";
}

public sealed class AuditEntryCopy
{
    public string AgentId { get; set; } = "";
    public long Seq { get; set; }

    /// <summary>The entry as one canonical NDJSON line (keys sorted), byte for byte what the agent wrote.</summary>
    public string Raw { get; set; } = "";

    public string Hash { get; set; } = "";
    public string PrevHash { get; set; } = "";
    public string Type { get; set; } = "";
    public DateTimeOffset Time { get; set; }
    public string? RunId { get; set; }
    public string? Actor { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }
}

public sealed class AuditChain
{
    public string AgentId { get; set; } = "";
    public long VerifiedThroughSeq { get; set; }
    public string LastHash { get; set; } = AuditGenesis.Hash;
    public long? BrokenAtSeq { get; set; }
    public string? BrokenReason { get; set; }
    public DateTimeOffset? BrokenAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public static class AuditGenesis
{
    public const string Hash = "0000000000000000000000000000000000000000000000000000000000000000";
}

public sealed class PortalAction
{
    public long Id { get; set; }
    public DateTimeOffset Time { get; set; }
    public string UserId { get; set; } = "";
    public string UserName { get; set; } = "";
    public string Action { get; set; } = "";
    public string TargetType { get; set; } = "";
    public string TargetId { get; set; } = "";

    /// <summary>jsonb. Never token values or `sets` values.</summary>
    public string? Data { get; set; }

    /// <summary>One more than the entry before. Null: from before entries were sealed.</summary>
    public long? Seq { get; set; }

    /// <summary>The seal of the entry before.</summary>
    public string? Previous { get; set; }

    /// <summary>What makes the fingerprint of the user impossible to guess. Gone when the user has left.</summary>
    public string? WhoSalt { get; set; }

    public string? WhoHash { get; set; }

    /// <summary>The same for <see cref="Data"/>.</summary>
    public string? DataSalt { get; set; }

    public string? DataHash { get; set; }

    public string? Seal { get; set; }
}

/// <summary>Where the sealed entries of <see cref="PortalAction"/> begin and end. One row.</summary>
public sealed class PortalActionChain
{
    public int Id { get; set; } = 1;

    /// <summary>The newest entry.</summary>
    public long Seq { get; set; }

    public string Seal { get; set; } = AuditGenesis.Hash;

    /// <summary>The newest entry that was deleted because it was old, and the seal that says so.</summary>
    public long DeletedThrough { get; set; }

    public string? DeletedSeal { get; set; }
}

/// <summary>
/// One piece of portal usage reported by the browser: active time on a page, or a named action.
/// Never a URL, a query string, a field value or a keystroke.
/// </summary>
public sealed class UsageEvent
{
    public long Id { get; set; }

    /// <summary>When it happened, as reported by the browser and checked against the server's clock.</summary>
    public DateTimeOffset Time { get; set; }

    public string UserId { get; set; } = "";
    public string UserName { get; set; } = "";

    /// <summary>One browser tab's visit, so time can be counted per sitting.</summary>
    public string SessionId { get; set; } = "";

    /// <summary>`view` (active seconds on a page) or `action` (something the user did).</summary>
    public string Kind { get; set; } = "";

    /// <summary>A screen of the portal: overview, explore, dashboards, runs, settings ...</summary>
    public string Page { get; set; } = "";

    /// <summary>The part of the page: a tab, view or settings section. Empty when the page has none.</summary>
    public string Section { get; set; } = "";

    /// <summary>What was done (actions only), such as `filter.changed` or `tile.added`.</summary>
    public string Name { get; set; } = "";

    /// <summary>What it was done to (a workflow, rule or dashboard id). Empty when not about one thing.</summary>
    public string Target { get; set; } = "";

    /// <summary>Active seconds (views only).</summary>
    public int Seconds { get; set; }
}

/// <summary>A license uploaded by an admin in the portal (PUT /api/v1/licenses/{product}). One per product.</summary>
public sealed class StoredLicense
{
    /// <summary>fbmcp-c or daph.</summary>
    public string Product { get; set; } = "";

    /// <summary>The FBM1 token. It is not a secret (anyone may read a license); it is never written to portal_actions.</summary>
    public string Token { get; set; } = "";

    public string Jti { get; set; } = "";
    public string Customer { get; set; } = "";

    /// <summary>Null for a perpetual license.</summary>
    public DateTimeOffset? ExpiresAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
    public string UpdatedBy { get; set; } = "";
}

/// <summary>
/// license_state: the latest time the server has seen. A clock set back more than a day before it is clock skew
/// (fbmcp-l README, section 2), so turning the clock back does not revive an expired license.
/// </summary>
public sealed class LicenseClock
{
    public const string ClockKey = "clock";

    public string Key { get; set; } = ClockKey;
    public DateTimeOffset HighWater { get; set; }
}

/// <summary>A user's own dashboard of AI-mode tiles. Only its owner reads or changes it.</summary>
public sealed class Dashboard
{
    public Guid Id { get; set; }

    /// <summary>The Keycloak sub of the owner.</summary>
    public string OwnerId { get; set; } = "";

    /// <summary>The owner's user name when it was last saved, shown to others on a shared dashboard.</summary>
    public string OwnerName { get; set; } = "";

    /// <summary>"private" (only the owner) or "everyone" (every signed-in user may read it; only the owner changes it).</summary>
    public string Visibility { get; set; } = "private";

    /// <summary>The owner's folder for this dashboard (1-40 characters), or null for none. A label for the picker, nothing more.</summary>
    public string? Folder { get; set; }

    public string Title { get; set; } = "";

    /// <summary>jsonb: the tiles in order, each with its id, width and spec.</summary>
    public string Tiles { get; set; } = "[]";

    /// <summary>jsonb, nullable: the filter bar (range or from and to, workflow, terminal); null when none is set.</summary>
    public string? Filters { get; set; }

    /// <summary>Goes up by one on each change; the ETag is made from it.</summary>
    public int Version { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>One user a dashboard is shared with, and what they may do: "view" or "edit".</summary>
public sealed class DashboardShare
{
    public Guid DashboardId { get; set; }
    public string UserId { get; set; } = "";

    /// <summary>The user's name when the share was saved, so the dialog lists it without asking fbmcp-a.</summary>
    public string? UserName { get; set; }

    public string Access { get; set; } = "view";
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// One user's named workflow groups, as one jsonb list. Only the portal's workflow
/// picker reads them; they change no data and no workflow.
/// </summary>
public sealed class WorkflowGroupList
{
    /// <summary>The Keycloak sub of the owner.</summary>
    public string OwnerId { get; set; } = "";

    /// <summary>jsonb: the groups in order, each with its name and workflow ids.</summary>
    public string Groups { get; set; } = "[]";

    /// <summary>Goes up by one on each save; the ETag is made from it.</summary>
    public int Version { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>One user's questions and tokens with one model of the AI assistant on one UTC day.</summary>
public sealed class AssistantUsage
{
    public DateOnly Day { get; set; }
    public string UserId { get; set; } = "";
    public string Model { get; set; } = "";

    /// <summary>The name the user had last.</summary>
    public string UserName { get; set; } = "";

    public int Questions { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
}

/// <summary>
/// Tokens set aside for an answer that is being written. The answer's real use replaces them. When it never arrives,
/// they stay counted: an answer that nobody could count did cost something.
/// </summary>
public sealed class AssistantReservation
{
    public Guid Id { get; set; }

    /// <summary>The UTC day the answer began on, and counts for.</summary>
    public DateOnly Day { get; set; }

    public string UserId { get; set; } = "";
    public string UserName { get; set; } = "";
    public string Model { get; set; } = "";
    public long Tokens { get; set; }
}

/// <summary>The most tokens the whole installation may use in a UTC month, all users and models together.</summary>
public sealed class AssistantBudgetRow
{
    /// <summary>Always 1: there is one row, and none until an admin changes the budget.</summary>
    public int Id { get; set; } = 1;

    public long MonthlyTokens { get; set; }
    public string UpdatedBy { get; set; } = "";
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>
/// The installation's own instructions for the AI assistant in one dashboard vertical. The
/// assistant's shipped rules for the vertical live in fbmcp-assist; this row only adds to them.
/// </summary>
public sealed class AssistantPrompt
{
    /// <summary>The vertical: monitoring, schools, hotels, financial, real-estate or general.</summary>
    public string Preset { get; set; } = "";

    /// <summary>The added instructions (at most 2,000 characters), or empty for none.</summary>
    public string Instructions { get; set; } = "";

    /// <summary>jsonb, nullable: the starter questions shown in the chat; null keeps the shipped ones.</summary>
    public string? Starters { get; set; }

    /// <summary>Goes up by one on each save; the ETag is made from it.</summary>
    public int Version { get; set; }

    /// <summary>The user name of who saved it last.</summary>
    public string UpdatedBy { get; set; } = "";

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>One rating of an assistant answer. Admins read them to improve the prompts.</summary>
public sealed class AssistantFeedback
{
    public Guid Id { get; set; }
    public string UserId { get; set; } = "";
    public string UserName { get; set; } = "";

    /// <summary>"up" or "down".</summary>
    public string Rating { get; set; } = "";

    /// <summary>The vertical the question was asked in, or null.</summary>
    public string? Preset { get; set; }

    /// <summary>The model that answered, as fbmcp-assist named it.</summary>
    public string? Model { get; set; }

    public string Question { get; set; } = "";
    public string Answer { get; set; } = "";
    public string? Comment { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// A user's report: a title, a date range and blocks (headings, text, charts,
/// tables, KPI rows, page breaks). A finalised report keeps the numbers of its charts, so an export matches its text.
/// </summary>
public sealed class ReportDocument
{
    public Guid Id { get; set; }

    /// <summary>The Keycloak sub of the owner.</summary>
    public string OwnerId { get; set; } = "";

    /// <summary>The owner's user name when it was last saved.</summary>
    public string OwnerName { get; set; } = "";

    /// <summary>"private" (only the owner) or "everyone" (every signed-in user may read it; only the owner changes it).</summary>
    public string Visibility { get; set; } = "private";

    public string Title { get; set; } = "";

    /// <summary>The vertical the report is about, or null.</summary>
    public string? Preset { get; set; }

    /// <summary>A relative range (last_7d, ...) or null with From and To.</summary>
    public string? Range { get; set; }

    public DateTimeOffset? From { get; set; }
    public DateTimeOffset? To { get; set; }

    /// <summary>jsonb: the blocks in order.</summary>
    public string Blocks { get; set; } = "[]";

    /// <summary>"draft" or "final".</summary>
    public string Status { get; set; } = "draft";

    public DateTimeOffset? FinalizedAt { get; set; }

    /// <summary>Goes up by one on each change; the ETag is made from it.</summary>
    public int Version { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    // An automatic report. All null or false for a user's own report.

    /// <summary>"daily", "weekly" or "monthly".</summary>
    public string? Cadence { get; set; }

    /// <summary>The title of the workspace the report is about.</summary>
    public string? Workspace { get; set; }

    /// <summary>The workflows its numbers come from.</summary>
    public string[]? Workflows { get; set; }

    /// <summary>When its numbers were read.</summary>
    public DateTimeOffset? ProducedAt { get; set; }

    /// <summary>True for the report that says a feed has stopped.</summary>
    public bool NoData { get; set; }

    /// <summary>True when data of its days arrived after <see cref="ProducedAt"/>.</summary>
    public bool NewerData { get; set; }

    /// <summary>The AI summary: one of <see cref="ReportAiStates"/>.</summary>
    public string? AiState { get; set; }

    /// <summary>Why there is no AI summary, for people.</summary>
    public string? AiNote { get; set; }

    public int AiAttempts { get; set; }
}

/// <summary>Where the AI summary of an automatic report stands.</summary>
public static class ReportAiStates
{
    public const string Pending = "pending";
    public const string Added = "added";

    /// <summary>AI mode was off, or fbmcp-c does not know fbmcp-assist.</summary>
    public const string Off = "off";

    public const string Failed = "failed";

    /// <summary>The schedule does not use AI.</summary>
    public const string Never = "never";
}

/// <summary>
/// The settings and progress of one workspace's daily, weekly or monthly automatic report.
/// Without a row the defaults apply.
/// </summary>
public sealed class ReportSchedule
{
    public string Preset { get; set; } = "";
    public string Workspace { get; set; } = "";
    public string Cadence { get; set; } = "";
    public bool Enabled { get; set; }
    public bool UseAi { get; set; }

    /// <summary>The first day of the newest period a report was made for. Kept here, so a deleted report does not come back.</summary>
    public DateOnly? LastFrom { get; set; }

    public DateTimeOffset? LastAt { get; set; }
    public bool LastNoData { get; set; }

    /// <summary>The user who last changed the settings; empty when nobody has.</summary>
    public string UpdatedBy { get; set; } = "";

    public DateTimeOffset? UpdatedAt { get; set; }
}

/// <summary>One advert of a home at one agency. Its rows in the store are never changed; this says which home it is.</summary>
public sealed class HomeListing
{
    /// <summary>Counts up from the first listing seen. The smallest number of a home's listings is the home's number.</summary>
    public long Number { get; set; }

    public string Workflow { get; set; } = "";
    public string ListingId { get; set; } = "";

    /// <summary>The currency its prices are in: listings of two markets are never compared.</summary>
    public string Market { get; set; } = "";

    public DateOnly FirstDay { get; set; }
    public DateOnly LastDay { get; set; }

    /// <summary>The home's number when the listing is one of several of a home; null when it is a home by itself.</summary>
    public long? Home { get; set; }

    /// <summary>The facts of its latest day, as the agency wrote them (jsonb).</summary>
    public string Facts { get; set; } = "{}";
}

/// <summary>Two listings that may be one home: what the matching said and what a person answered.</summary>
public sealed class HomePair
{
    /// <summary>The smaller of the two listing numbers.</summary>
    public long A { get; set; }

    public long B { get; set; }
    public string Market { get; set; } = "";

    /// <summary>When the matching first called them the same. It stays: a price changed at one agency first does not part a home.</summary>
    public DateTimeOffset? JoinedAt { get; set; }

    /// <summary>When the matching last returned the pair; null for a pair only a person named.</summary>
    public DateTimeOffset? SeenAt { get; set; }

    public double Probability { get; set; }
    public double Bits { get; set; }

    /// <summary>Why a high score is still only possible, as fbmcp-ml names it.</summary>
    public string? Caution { get; set; }

    /// <summary>What each fact said for or against (jsonb).</summary>
    public string Reasons { get; set; } = "[]";

    /// <summary>same, different or unsure; null when nobody has answered. It always wins over the matching.</summary>
    public string? Answer { get; set; }

    public string? AnsweredBy { get; set; }
    public DateTimeOffset? AnsweredAt { get; set; }

    /// <summary>True when the link breaks a rule, such as two adverts online at one agency, and is not followed.</summary>
    public bool Refused { get; set; }
}

/// <summary>How far the matching of one market is.</summary>
public sealed class HomeMarket
{
    public string Market { get; set; } = "";

    /// <summary>The last read of each workflow that is in <c>home_listings</c>: workflow to run id and day (jsonb).</summary>
    public string Reads { get; set; } = "{}";

    /// <summary>What fbmcp-ml learned, sent back so that the same facts keep the same score (jsonb).</summary>
    public string? Model { get; set; }

    /// <summary>True when listings changed since the last matching.</summary>
    public bool Waiting { get; set; }

    public DateTimeOffset? TriedAt { get; set; }
    public DateTimeOffset? MatchedAt { get; set; }

    /// <summary>Why the last try did not work; null when it did.</summary>
    public string? Note { get; set; }
}

/// <summary>A user's saved filters for the portal's top filter bar: one row per user, read and replaced whole.</summary>
public sealed class SavedFilterList
{
    /// <summary>The Keycloak sub of the owner.</summary>
    public string OwnerId { get; set; } = "";

    /// <summary>jsonb: the filters in order, each with its name, time, workflows, source and conditions.</summary>
    public string Filters { get; set; } = "[]";

    /// <summary>Goes up by one on each save; the ETag is made from it.</summary>
    public int Version { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>
/// The cursor and read lease of a workflow that reads a source: one row per workflow.
/// </summary>
public sealed class SourceCursor
{
    public string WorkflowId { get; set; } = "";

    /// <summary>What the source reads, as the agent hashed it; a cursor of another fingerprint is not used.</summary>
    public string? Fingerprint { get; set; }

    /// <summary>The library's opaque cursor token: the next read starts after it.</summary>
    public string? Cursor { get; set; }

    /// <summary>The run that stored the cursor. An older run never replaces it.</summary>
    public string? CursorRunId { get; set; }

    public string? CursorAgentId { get; set; }
    public DateTimeOffset? SavedAt { get; set; }

    /// <summary>The agent reading the source now, if any.</summary>
    public string? LeaseAgentId { get; set; }

    public string? LeaseRunId { get; set; }

    /// <summary>When the read lease ends unless the agent renews it.</summary>
    public DateTimeOffset? LeaseUntil { get; set; }
}

public sealed class DetectionSettingsRow
{
    /// <summary>Always 1: there is one row.</summary>
    public int Id { get; set; } = 1;

    /// <summary>jsonb: an object of setting name to number, only the overrides.</summary>
    public string Values { get; set; } = "{}";

    /// <summary>Goes up by one on each save; the ETag is made from it.</summary>
    public int Version { get; set; }

    public string UpdatedBy { get; set; } = "";
    public DateTimeOffset UpdatedAt { get; set; }
}

public static class AlertStates
{
    public const string Pending = "pending";
    public const string Firing = "firing";
    public const string Acknowledged = "acknowledged";
    public const string Resolved = "resolved";

    public static IReadOnlyList<string> All { get; } = [Pending, Firing, Acknowledged, Resolved];
}

public static class AlertSeverities
{
    public const string Critical = "critical";
    public const string Warning = "warning";
    public const string Info = "info";

    public static IReadOnlyList<string> All { get; } = [Critical, Warning, Info];
}

public static class AlertKinds
{
    public const string EventsSpike = "events_spike";
    public const string EntitySpike = "entity_spike";
    public const string RuleProblem = "rule_problem";
    public const string RuleDuration = "rule_duration";
    public const string MlAnomaly = "ml_anomaly";
    public const string NoData = "no_data";
    public const string AgentOffline = "agent_offline";

    public static IReadOnlyList<string> All { get; } =
        [EventsSpike, EntitySpike, RuleProblem, RuleDuration, MlAnomaly, NoData, AgentOffline];
}

public static class NotificationChannelKinds
{
    public const string Slack = "slack";
    public const string Teams = "teams";
    public const string Email = "email";
    public const string PagerDuty = "pagerduty";
    public const string Opsgenie = "opsgenie";
    public const string Webhook = "webhook";

    public static IReadOnlyList<string> All { get; } = [Slack, Teams, Email, PagerDuty, Opsgenie, Webhook];
}

public static class ChangeEventKinds
{
    public const string Deploy = "deploy";
    public const string Config = "config";
    public const string Incident = "incident";
    public const string Annotation = "annotation";

    public static IReadOnlyList<string> All { get; } = [Deploy, Config, Incident, Annotation];
}

/// <summary>One server-evaluated alert instance, deduplicated by fingerprint.</summary>
public sealed class AlertInstance
{
    public string Id { get; set; } = "";
    public string Fingerprint { get; set; } = "";
    public string Workspace { get; set; } = "";
    public string? WorkflowId { get; set; }
    public string Kind { get; set; } = "";
    public string SignalKey { get; set; } = "";
    public string? Entity { get; set; }
    public string Title { get; set; } = "";
    public string Summary { get; set; } = "";
    public string Severity { get; set; } = AlertSeverities.Warning;
    public string State { get; set; } = AlertStates.Pending;
    public DateTimeOffset FirstSeenAt { get; set; }
    public DateTimeOffset? FiringSince { get; set; }
    public DateTimeOffset LastEvaluatedAt { get; set; }
    public DateTimeOffset? ClearSince { get; set; }
    public DateTimeOffset? AcknowledgedAt { get; set; }
    public string? AcknowledgedBy { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }
    public string? ResolvedBy { get; set; }
    public string? SilencedBy { get; set; }
    public string? IncidentId { get; set; }
    public string? IncidentKey { get; set; }
    public DateTimeOffset? LastNotifiedAt { get; set; }

    /// <summary>jsonb: numeric measurements, thresholds and drill-down context.</summary>
    public string Snapshot { get; set; } = "{}";

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>One state transition in an alert's lifecycle.</summary>
public sealed class AlertTransition
{
    public long Id { get; set; }
    public string AlertId { get; set; } = "";
    public string? FromState { get; set; }
    public string ToState { get; set; } = "";
    public string Actor { get; set; } = "system";
    public string? Note { get; set; }
    public DateTimeOffset At { get; set; }
}

/// <summary>A scheduled or ad-hoc maintenance window / silence suppressing outbound notifications.</summary>
public sealed class AlertSilence
{
    public string Id { get; set; } = "";
    public string? Workspace { get; set; }
    public string WorkflowIds { get; set; } = "[]";
    public string Entities { get; set; } = "[]";
    public string RuleNames { get; set; } = "[]";
    public string Severities { get; set; } = "[]";
    public string Comment { get; set; } = "";
    public DateTimeOffset StartsAt { get; set; }
    public DateTimeOffset EndsAt { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>A configured outbound notification sink (Slack, Teams, Email, PagerDuty, Opsgenie, Webhook).</summary>
public sealed class NotificationChannel
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Kind { get; set; } = NotificationChannelKinds.Webhook;
    public bool Enabled { get; set; } = true;

    /// <summary>jsonb: non-secret settings (recipient, host, custom headers).</summary>
    public string Config { get; set; } = "{}";

    /// <summary>Encrypted at rest via IDataProtectionProvider; never returned to clients.</summary>
    public string? ProtectedSecret { get; set; }

    public string? SecretHint { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>An ordered alert routing rule mapping alert criteria to channels and auto-incident actions.</summary>
public sealed class NotificationRoute
{
    public string Id { get; set; } = "";
    public int SortOrder { get; set; }
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public string? Workspace { get; set; }
    public string WorkflowIds { get; set; } = "[]";
    public string Severities { get; set; } = "[]";
    public string ChannelIds { get; set; } = "[]";
    public bool AutoCreateIncident { get; set; }
    public bool AutoResolveIncident { get; set; }
    public int RepeatIntervalMin { get; set; } = 60;
    public int GroupWaitSec { get; set; } = 60;
    public int Version { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>Delivery log entry for an alert notification attempt.</summary>
public sealed class NotificationDelivery
{
    public long Id { get; set; }
    public string AlertId { get; set; } = "";
    public string ChannelId { get; set; } = "";
    public string ChannelName { get; set; } = "";
    public string ChannelKind { get; set; } = "";
    public string Status { get; set; } = "";
    public string? Error { get; set; }
    public int LatencyMs { get; set; }
    public DateTimeOffset At { get; set; }
}

/// <summary>A deployment, config change, incident marker or manual annotation overlaid on monitoring timelines.</summary>
public sealed class ChangeEvent
{
    public string Id { get; set; } = "";
    public string Workspace { get; set; } = "";
    public DateTimeOffset Ts { get; set; }
    public string Kind { get; set; } = ChangeEventKinds.Deploy;
    public string Title { get; set; } = "";
    public string? Version { get; set; }
    public string? Actor { get; set; }
    public string? Url { get; set; }
    public string WorkflowIds { get; set; } = "[]";
    public string? Entity { get; set; }
    public string? Metadata { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>Per-workflow retention overrides; 0 inherits the global RetentionOptions default.</summary>
public sealed class WorkflowRetentionPolicy
{
    public string WorkflowId { get; set; } = "";
    public int RunResultsDays { get; set; }
    public string UpdatedBy { get; set; } = "";
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>One distributed trace span ingested into fbmcp-c.</summary>
public sealed class TraceSpan
{
    public string SpanId { get; set; } = "";
    public string TraceId { get; set; } = "";
    public string? ParentSpanId { get; set; }
    public string Workspace { get; set; } = "";
    public string Service { get; set; } = "";
    public string Operation { get; set; } = "";
    public string Kind { get; set; } = "internal";
    public string Status { get; set; } = "ok";
    public string? StatusMessage { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public double DurationMs { get; set; }
    public string? Entity { get; set; }

    /// <summary>jsonb: span attributes and tags.</summary>
    public string Attributes { get; set; } = "{}";
}

/// <summary>A directed service or entity dependency edge (auto-discovered from spans or declared manually).</summary>
public sealed class TopologyEdge
{
    public string Id { get; set; } = "";
    public string Workspace { get; set; } = "";
    public string SourceNode { get; set; } = "";
    public string SourceKind { get; set; } = "service";
    public string TargetNode { get; set; } = "";
    public string TargetKind { get; set; } = "service";
    public string Relation { get; set; } = "calls";
    public string Origin { get; set; } = "manual";
    public long CallCount { get; set; }
    public long ErrorCount { get; set; }
    public double P95Ms { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }
}
