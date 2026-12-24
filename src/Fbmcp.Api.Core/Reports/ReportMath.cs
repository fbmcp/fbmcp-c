// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json.Nodes;
using Fbmcp.Api.Core.Rules;
using Fbmcp.Api.Data;

namespace Fbmcp.Api.Core.Reports;

/// <summary>
/// The attention thresholds a report flags issues with. The defaults are DetectionSettingsService's, with the portal-wide
/// settings on top (<see cref="From"/>); a workflow's own thresholds override them, the same keys fbmcp-c accepts on
/// PUT /workflows/{id}/thresholds.
/// </summary>
internal sealed record ReportThresholds(
    double EventsRatio = 2, double EventsMinExtra = 100, double TerminalRatio = 4, double TerminalMinExtra = 200,
    double FailRatio = 2, double FailMin = 20, double SlowRatio = 1.5, double SlowMin = 20)
{
    public static readonly ReportThresholds Defaults = new();

    /// <summary>The thresholds in the portal-wide settings (every setting, defaults included).</summary>
    public static ReportThresholds From(IReadOnlyDictionary<string, double> s) => new(
        s["eventsRatio"], s["eventsMinExtra"], s["terminalRatio"], s["terminalMinExtra"],
        s["failRatio"], s["failMin"], s["slowRatio"], s["slowMin"]);

    /// <summary>A workflow's own thresholds on top of <paramref name="baseline"/> (default: the defaults).</summary>
    public static ReportThresholds Parse(string? json, ReportThresholds? baseline = null)
    {
        ReportThresholds d = baseline ?? Defaults;
        if (json is null || JsonNode.Parse(json) is not JsonObject o) return d;
        double Get(string key, double fallback) =>
            o[key] is JsonValue v && v.TryGetValue(out double n) && double.IsFinite(n) ? n : fallback;
        return new ReportThresholds(
            Get("eventsRatio", d.EventsRatio), Get("eventsMinExtra", d.EventsMinExtra),
            Get("terminalRatio", d.TerminalRatio), Get("terminalMinExtra", d.TerminalMinExtra),
            Get("failRatio", d.FailRatio), Get("failMin", d.FailMin),
            Get("slowRatio", d.SlowRatio), Get("slowMin", d.SlowMin));
    }
}

/// <summary>A period of a report's range before its numbers are known.</summary>
internal sealed record PeriodSlot(DateOnly Key, DateOnly Start, DateOnly End, string Label);

/// <summary>The arithmetic of a report, without the database, so it can be tested on its own.</summary>
internal static class ReportMath
{
    public const int MaxDays = 366;
    public const int MaxTop = 50;
    public const int MaxWorkflows = 20;

    /// <summary>Days up to 31 days, weeks up to 180, months above.</summary>
    public static ReportGranularity Auto(int days) => days <= 31 ? ReportGranularity.Day : days <= 180 ? ReportGranularity.Week : ReportGranularity.Month;

    public static string Unit(ReportGranularity g) => g switch
    {
        ReportGranularity.Day => "day",
        ReportGranularity.Week => "week",
        _ => "month",
    };

    public static int Days(DateOnly from, DateOnly to) => to.DayNumber - from.DayNumber + 1;

    public static IEnumerable<DateOnly> EachDay(DateOnly from, DateOnly to)
    {
        for (DateOnly d = from; d <= to; d = d.AddDays(1)) yield return d;
    }

    /// <summary>The first day of the day's period: the day itself, its week's Monday, or its month's first day (like Postgres date_trunc).</summary>
    public static DateOnly Truncate(DateOnly day, ReportGranularity g) => g switch
    {
        ReportGranularity.Day => day,
        ReportGranularity.Week => day.AddDays(-(((int)day.DayOfWeek + 6) % 7)),
        _ => new DateOnly(day.Year, day.Month, 1),
    };

    /// <summary>The periods that cover the range, in order, each clipped to it.</summary>
    public static IReadOnlyList<PeriodSlot> Periods(DateOnly from, DateOnly to, ReportGranularity g)
    {
        var result = new List<PeriodSlot>();
        DateOnly key = Truncate(from, g);
        while (key <= to)
        {
            DateOnly next = g switch
            {
                ReportGranularity.Day => key.AddDays(1),
                ReportGranularity.Week => key.AddDays(7),
                _ => key.AddMonths(1),
            };
            DateOnly start = key < from ? from : key, end = next.AddDays(-1) > to ? to : next.AddDays(-1);
            string label = g switch
            {
                ReportGranularity.Day => Iso(start),
                ReportGranularity.Week => start == end ? Iso(start) : $"{Iso(start)} to {Iso(end)}",
                _ => key.ToString("yyyy-MM", CultureInfo.InvariantCulture),
            };
            result.Add(new PeriodSlot(key, start, end, label));
            key = next;
        }
        return result;
    }

    /// <summary>Sorted days as runs of consecutive days.</summary>
    public static IReadOnlyList<ReportSpan> Spans(IReadOnlyList<DateOnly> days)
    {
        var spans = new List<ReportSpan>();
        foreach (DateOnly d in days)
        {
            if (spans.Count > 0 && spans[^1].To.AddDays(1) == d) spans[^1] = spans[^1] with { To = d };
            else spans.Add(new ReportSpan(d, d));
        }
        return spans;
    }

    public static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static double? PerDay(long matched, int days) => Rate(matched, days) is { } r ? Round(r) : null;

    /// <summary>Matches per day, not rounded: changes are computed from these, so rounding does not skew them.</summary>
    public static double? Rate(long matched, int days) => days > 0 ? (double)matched / days : null;

    /// <summary>The change from <paramref name="previous"/> to <paramref name="current"/> in percent; null without a previous value above zero.</summary>
    public static double? ChangePct(double? current, double? previous) =>
        current is { } c && previous is { } p && p > 0 ? Round((c - p) / p * 100) : null;

    public static double Round(double v) => Math.Round(v, 2, MidpointRounding.AwayFromZero);

    /// <summary>A failure share, 0-1, to 4 decimals: 2 would turn 20 of 6,182 into 0 and 29.63% into 30%.</summary>
    public static double Share(long failures, long instances) => Math.Round((double)failures / instances, 4, MidpointRounding.AwayFromZero);

    /// <summary>The change in matches per day between two counts.</summary>
    public static double? ChangePct(ReportCounts current, ReportCounts previous) =>
        ChangePct(Rate(current.Matched, current.DaysWithData), Rate(previous.Matched, previous.DaysWithData));

    public static ReportCounts Counts(ReportGroup? g) => g is null
        ? ReportCounts.None
        : new ReportCounts(g.Matched, g.DaysWithData, PerDay(g.Matched, g.DaysWithData), g.TerminalsChecked, g.TerminalsMatched, g.Runs);

    /// <summary>Rule counts from totals split by outcome, plus (when given) the unsplit total's durations.</summary>
    public static ReportRuleCounts RuleCounts(IEnumerable<RuleTotal> byOutcome, RuleTotal? plain = null)
    {
        long instances = 0, failures = 0, badMs = 0;
        foreach (RuleTotal t in byOutcome)
        {
            instances += t.Count;
            if (!t.IsBad) continue;
            failures += t.Count;
            badMs += t.TotalMs;
        }
        if (instances == 0 && plain is null) return ReportRuleCounts.None;
        return new ReportRuleCounts(instances, failures, instances > 0 ? Share(failures, instances) : null,
            plain?.Durations.Count ?? 0, plain?.Durations.P95, badMs);
    }

    /// <summary>Adds rule counts up. Percentiles do not add, so the sum has no p95.</summary>
    public static ReportRuleCounts Add(IEnumerable<ReportRuleCounts> counts)
    {
        long instances = 0, failures = 0, timed = 0, badMs = 0;
        foreach (ReportRuleCounts c in counts)
        {
            instances += c.Instances;
            failures += c.Failures;
            timed += c.Timed;
            badMs += c.BadMs;
        }
        return instances == 0 ? ReportRuleCounts.None
            : new ReportRuleCounts(instances, failures, Share(failures, instances), timed, null, badMs);
    }

    public static ReportFacts Facts(IReadOnlyList<string> x, IReadOnlyList<double?> values)
    {
        var points = new List<ReportPoint>();
        for (int i = 0; i < values.Count; i++)
        {
            if (values[i] is { } v) points.Add(new ReportPoint(x[i], v));
        }
        if (points.Count == 0) return new ReportFacts(0, 0, null, null, null, []);
        double total = points.Sum(p => p.Value), mean = total / points.Count;
        ReportPoint peak = points[0], low = points[0];
        foreach (ReportPoint p in points)
        {
            if (p.Value > peak.Value) peak = p;
            if (p.Value < low.Value) low = p;
        }
        List<ReportPoint> outliers = [];
        if (points.Count >= 5)
        {
            double sd = Math.Sqrt(points.Sum(p => (p.Value - mean) * (p.Value - mean)) / points.Count);
            if (sd > 0) outliers = [.. points.Where(p => Math.Abs(p.Value - mean) > 2 * sd)];
        }
        return new ReportFacts(points.Count, Round(total), Round(mean), peak, low, outliers);
    }

    public static ReportSeries Series(string name, IReadOnlyList<string> x, IReadOnlyList<double?> values) =>
        new(name, values, Facts(x, values));

    /// <summary>
    /// Marks the worst (highest PerDay) and best (lowest PerDay) of the periods with data. With one period with data,
    /// it is the worst only.
    /// </summary>
    public static IReadOnlyList<ReportPeriod> MarkWorstAndBest(IReadOnlyList<ReportPeriod> periods)
    {
        ReportPeriod[] withData = [.. periods.Where(p => p.Counts.PerDay is not null)];
        if (withData.Length == 0) return periods;
        ReportPeriod worst = withData.OrderByDescending(p => p.Counts.PerDay).ThenBy(p => p.Start).First();
        ReportPeriod? best = withData.Length > 1 ? withData.OrderBy(p => p.Counts.PerDay).ThenBy(p => p.Start).First() : null;
        if (best is not null && best.Counts.PerDay == worst.Counts.PerDay) best = null;
        return [.. periods.Select(p => p with { Worst = ReferenceEquals(p, worst), Best = ReferenceEquals(p, best) })];
    }

    /// <summary>
    /// Worst terminals: highest PerDay first, at most half of them, so a small fleet still has a best list. Best:
    /// lowest PerDay among terminals reported by at least half the median number of runs, leaving out the worst ones.
    /// </summary>
    public static ReportTerminals RankTerminals(IReadOnlyList<ReportTerminalRow> rows, int top)
    {
        if (rows.Count == 0) return new ReportTerminals(0, 0, [], []);
        int[] runs = [.. rows.Select(r => r.Runs).Order()];
        double median = runs.Length % 2 == 1 ? runs[runs.Length / 2] : (runs[runs.Length / 2 - 1] + runs[runs.Length / 2]) / 2.0;
        int minRuns = Math.Max(1, (int)Math.Ceiling(median / 2));
        ReportTerminalRow[] worst = [.. rows.Where(r => r.Matched > 0)
            .OrderByDescending(r => r.PerDay).ThenByDescending(r => r.Matched).ThenBy(r => r.Terminal, StringComparer.Ordinal).Take(Math.Min(top, (rows.Count + 1) / 2))];
        HashSet<string> inWorst = [.. worst.Select(r => r.Terminal)];
        ReportTerminalRow[] best = [.. rows.Where(r => r.Runs >= minRuns && !inWorst.Contains(r.Terminal))
            .OrderBy(r => r.PerDay).ThenByDescending(r => r.Runs).ThenBy(r => r.Terminal, StringComparer.Ordinal).Take(top)];
        return new ReportTerminals(rows.Count, minRuns, worst, best);
    }

    /// <summary>
    /// A rate that grew: at least <paramref name="ratio"/> times the previous one and at least
    /// <paramref name="minExtra"/> more. A previous rate of zero counts as grown only with <paramref name="fromZero"/>,
    /// as on the portal's Overview: terminals may grow from zero, workflow events may not.
    /// </summary>
    public static bool Grew(double current, double previous, double ratio, double minExtra, bool fromZero = false) =>
        current - previous >= minExtra && current > 0 && (previous > 0 ? current >= ratio * previous : fromZero);

    public static double? Ratio(double current, double previous) => previous > 0 ? Round(current / previous) : null;

    private static readonly string[] KindOrder =
        ["no_data", "rule_time", "workflow_events", "terminal_spike", "rule_failures", "rule_slow", "category_growth", "missing_days"];

    /// <summary>By kind, then the biggest change first (a null ratio, new since the comparison range, first of all).</summary>
    public static IReadOnlyList<ReportIssue> Sort(IEnumerable<ReportIssue> issues) =>
        [.. issues.OrderBy(i => Array.IndexOf(KindOrder, i.Kind)).ThenByDescending(i => i.Ratio ?? double.MaxValue)
            .ThenByDescending(i => i.Current).ThenBy(i => i.Subject, StringComparer.Ordinal)];
}
