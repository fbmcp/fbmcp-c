// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

namespace Fbmcp.Api.Core.Reports;

// The report that GET /api/v1/reports returns (docs/features/reports.md). It is built only for that endpoint, so the
// endpoint serializes these records as they are, without a separate DTO layer.

/// <summary>How a report splits its range into periods.</summary>
internal enum ReportGranularity
{
    Day,
    Week,
    Month,
}

/// <summary>What to report on. <see cref="To"/> and <see cref="CompareTo"/> are the last day, included.</summary>
internal sealed record ReportRequest(
    IReadOnlyList<string> Workflows, DateOnly From, DateOnly To, DateOnly CompareFrom, DateOnly CompareTo,
    ReportGranularity Granularity, int Top);

/// <summary>A whole report, top-down: summary, periods, the worst period up close, issues, terminals, charts.</summary>
internal sealed record Report(
    ReportRange Range, ReportCoverage Coverage, ReportSummary Summary, IReadOnlyList<ReportPeriod> Periods,
    ReportDrillDown? DrillDown, IReadOnlyList<ReportIssue> Issues, IReadOnlyList<ReportCategory> TopCategories,
    ReportTerminals Terminals, IReadOnlyList<ReportChart> Charts, IReadOnlyList<string> Notes);

/// <summary>The resolved ranges. Days are UTC calendar days; both ends are included.</summary>
internal sealed record ReportRange(
    IReadOnlyList<string> Workflows, DateOnly From, DateOnly To, int Days, string Granularity,
    DateOnly CompareFrom, DateOnly CompareTo, int CompareDays);

/// <summary>
/// Which days and terminals the numbers stand on. <see cref="MissingDays"/> are the spans of days of the range without
/// any dated summary of the workflows, <see cref="MissingDayCount"/> how many days they hold. <see cref="TerminalsWithoutSummaries"/> had summaries in the comparison range but none in
/// the range: with day grouping a terminal checked and found clean writes no summary, so they may be clean or unchecked.
/// </summary>
internal sealed record ReportCoverage(
    int DaysWithData, DateOnly? FirstDay, DateOnly? LastDay, int MissingDayCount, IReadOnlyList<ReportSpan> MissingDays, int TerminalsChecked,
    int TerminalsWithoutSummariesCount, IReadOnlyList<string> TerminalsWithoutSummaries, long UndatedMatched);

/// <summary>
/// Matched lines of one scope. <see cref="PerDay"/> is matched per day with data: ranges and periods with gaps in
/// their data stay comparable.
/// </summary>
internal sealed record ReportCounts(long Matched, int DaysWithData, double? PerDay, int TerminalsChecked, int TerminalsWithMatches, int Runs)
{
    public static readonly ReportCounts None = new(0, 0, null, 0, 0, 0);
}

/// <summary>Rule instances of one scope. Failures are failed plus timed out. <see cref="P95Ms"/> is null for periods.</summary>
internal sealed record ReportRuleCounts(long Instances, long Failures, double? FailureShare, long Timed, long? P95Ms, long BadMs = 0)
{
    public static readonly ReportRuleCounts None = new(0, 0, null, 0, null);
}

/// <summary>
/// A rule in the report. <see cref="CaseIsProblem"/>: every case is itself the problem (an outage), so read how many there
/// are and <c>badMs</c>, not the failure share.
/// </summary>
internal sealed record ReportRuleSummary(
    string Workflow, string Rule, string? Kind, ReportRuleCounts Current, ReportRuleCounts Previous,
    string Question, string CaseOne, string CaseMany, bool CaseIsProblem);

internal sealed record ReportWorkflowSummary(
    string Workflow, string? Description, ReportCounts Current, ReportCounts Previous, double? ChangePct,
    IReadOnlyList<ReportRuleSummary> Rules);

/// <summary>The executive summary: the whole set of workflows against the comparison range. ChangePct compares PerDay.</summary>
internal sealed record ReportSummary(
    ReportCounts Current, ReportCounts Previous, double? ChangePct, ReportRuleCounts Rules, ReportRuleCounts PreviousRules,
    IReadOnlyList<ReportWorkflowSummary> Workflows, int Issues);

/// <summary>One period of the range (clipped to it). Worst and Best compare PerDay between periods with data.</summary>
internal sealed record ReportPeriod(DateOnly Start, DateOnly End, string Label, ReportCounts Counts, ReportRuleCounts Rules, bool Worst, bool Best);

/// <summary>
/// The worst period up close: its parts one level finer (a month's weeks, a week's days; none for a day), the day with
/// the most matches, its top terminals and categories. <see cref="FinerNeedsRows"/> is true when the period is one
/// day: going below a day needs the row endpoints.
/// </summary>
internal sealed record ReportDrillDown(
    ReportPeriod Period, string Reason, string? PartsGranularity, IReadOnlyList<ReportPeriod> Parts, DateOnly? WorstDay,
    IReadOnlyList<ReportTerminalRow> TopTerminals, IReadOnlyList<ReportCategory> TopCategories, bool FinerNeedsRows);

/// <summary>Days from <see cref="From"/> to <see cref="To"/>, both included.</summary>
internal sealed record ReportSpan(DateOnly From, DateOnly To);

/// <summary>A category value with its matches per day of data against the comparison range.</summary>
internal sealed record ReportCategory(string Name, string Value, long Matched, long PreviousMatched, double? ChangePct);

/// <summary>
/// Something that stands out, found with the workflow's attention thresholds (or the defaults). Kinds, in order:
/// no_data, workflow_events, terminal_spike, rule_failures, rule_slow, category_growth, missing_days.
/// <see cref="Ratio"/> is null when the comparison value is zero.
/// </summary>
internal sealed record ReportIssue(string Kind, string? Workflow, string Subject, double Current, double Previous, double? Ratio, string Detail);

/// <summary>
/// One terminal over the range, all workflows of the report together. PerDay is matched per day with data of the
/// range; ActiveDays the days the terminal itself has dated summaries; Runs the runs that reported it.
/// </summary>
internal sealed record ReportTerminalRow(
    string Terminal, long Matched, double PerDay, int ActiveDays, int Runs, double? PreviousPerDay, double? ChangePct,
    long RuleInstances, long RuleFailures, double? FailureShare);

/// <summary>
/// Worst and best terminals. A terminal is a best candidate only when at least <see cref="MinRunsForBest"/> runs
/// reported it (half the median), so terminals that were checked less do not look best.
/// </summary>
internal sealed record ReportTerminals(int Ranked, int MinRunsForBest, IReadOnlyList<ReportTerminalRow> Worst, IReadOnlyList<ReportTerminalRow> Best);

/// <summary>A chart's data with what stands out in each series. Kind: line, bar, stacked or ranking.</summary>
internal sealed record ReportChart(string Id, string Kind, string Title, string Unit, string? Workflow, IReadOnlyList<string> X, IReadOnlyList<ReportSeries> Series);

/// <summary>Values line up with the chart's X; null means no data there (not zero).</summary>
internal sealed record ReportSeries(string Name, IReadOnlyList<double?> Values, ReportFacts Facts);

/// <summary>
/// Facts over a series' non-null values. Outliers are points more than two standard deviations from the mean,
/// looked for only with at least five points.
/// </summary>
internal sealed record ReportFacts(int Points, double Total, double? Mean, ReportPoint? Peak, ReportPoint? Low, IReadOnlyList<ReportPoint> Outliers);

internal sealed record ReportPoint(string X, double Value);
