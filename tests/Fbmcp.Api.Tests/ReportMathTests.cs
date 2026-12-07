// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Api.Core.Reports;

namespace Fbmcp.Api.Tests;

public class ReportMathTests
{
    private static DateOnly D(string s) => DateOnly.ParseExact(s, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    [Theory]
    [InlineData(1, "day")]
    [InlineData(31, "day")]
    [InlineData(32, "week")]
    [InlineData(180, "week")]
    [InlineData(181, "month")]
    [InlineData(366, "month")]
    public void Auto_granularity_follows_the_range_length(int days, string expected) =>
        Assert.Equal(expected, ReportMath.Unit(ReportMath.Auto(days)));

    [Fact]
    public void Weeks_start_on_monday_like_postgres_and_are_clipped_to_the_range()
    {
        // 2026-11-04 is a Wednesday; its week starts Monday 2026-11-02.
        Assert.Equal(D("2026-11-02"), ReportMath.Truncate(D("2026-11-04"), ReportGranularity.Week));
        Assert.Equal(D("2026-11-30"), ReportMath.Truncate(D("2026-11-30"), ReportGranularity.Week));
        Assert.Equal(D("2026-11-30"), ReportMath.Truncate(D("2026-12-06"), ReportGranularity.Week));

        IReadOnlyList<PeriodSlot> weeks = ReportMath.Periods(D("2026-11-04"), D("2026-11-17"), ReportGranularity.Week);
        Assert.Equal(["2026-11-04 to 2026-11-08", "2026-11-09 to 2026-11-15", "2026-11-16 to 2026-11-17"], weeks.Select(w => w.Label));
        Assert.Equal(D("2026-11-02"), weeks[0].Key);
        Assert.Equal(D("2026-11-04"), weeks[0].Start);
    }

    [Fact]
    public void Months_and_days_cover_the_range()
    {
        IReadOnlyList<PeriodSlot> months = ReportMath.Periods(D("2026-01-15"), D("2026-03-02"), ReportGranularity.Month);
        Assert.Equal(["2026-01", "2026-02", "2026-03"], months.Select(m => m.Label));
        Assert.Equal((D("2026-02-01"), D("2026-02-28")), (months[1].Start, months[1].End));
        Assert.Equal(D("2026-03-02"), months[2].End);
        Assert.Equal(3, ReportMath.Periods(D("2026-11-28"), D("2026-11-30"), ReportGranularity.Day).Count);
    }

    [Fact]
    public void Facts_skip_gaps_and_find_peak_low_and_outliers()
    {
        string[] x = ["a", "b", "c", "d", "e", "f", "g", "h"];
        ReportFacts f = ReportMath.Facts(x, [10, 11, null, 9, 10, 100, 10, 11]);
        Assert.Equal(7, f.Points);
        Assert.Equal(161, f.Total);
        Assert.Equal(new ReportPoint("f", 100), f.Peak);
        Assert.Equal(new ReportPoint("d", 9), f.Low);
        Assert.Equal([new ReportPoint("f", 100)], f.Outliers);

        ReportFacts few = ReportMath.Facts(["a", "b"], [1, 100]);
        Assert.Empty(few.Outliers);
        Assert.Null(ReportMath.Facts(["a"], [null]).Mean);
    }

    [Fact]
    public void Days_become_spans_of_consecutive_days()
    {
        Assert.Equal([new ReportSpan(D("2026-11-01"), D("2026-11-03")), new ReportSpan(D("2026-11-05"), D("2026-11-05"))],
            ReportMath.Spans([D("2026-11-01"), D("2026-11-02"), D("2026-11-03"), D("2026-11-05")]));
        Assert.Empty(ReportMath.Spans([]));
    }

    [Fact]
    public void Change_is_null_without_a_previous_value()
    {
        Assert.Equal(50, ReportMath.ChangePct(15, 10));
        Assert.Equal(-50, ReportMath.ChangePct(5, 10));
        Assert.Null(ReportMath.ChangePct(5, 0));
        Assert.Null(ReportMath.ChangePct(5, null));
    }

    [Fact]
    public void Growth_needs_the_ratio_and_the_extra()
    {
        Assert.True(ReportMath.Grew(300, 100, 2, 100));
        Assert.False(ReportMath.Grew(150, 100, 2, 10));  // ratio too small
        Assert.False(ReportMath.Grew(30, 10, 2, 100));   // extra too small
        Assert.False(ReportMath.Grew(150, 0, 2, 100));   // new: not for events
        Assert.True(ReportMath.Grew(150, 0, 2, 100, fromZero: true)); // new: yes for terminals
        Assert.False(ReportMath.Grew(0, 0, 2, 0));
    }

    [Fact]
    public void Worst_and_best_periods_compare_matches_per_day_with_data()
    {
        ReportPeriod P(string day, long matched, int days) =>
            new(D(day), D(day), day, new ReportCounts(matched, days, ReportMath.PerDay(matched, days), 1, 1, 1), ReportRuleCounts.None, false, false);
        IReadOnlyList<ReportPeriod> marked = ReportMath.MarkWorstAndBest([P("2026-11-01", 10, 1), P("2026-11-02", 0, 0), P("2026-11-03", 30, 1), P("2026-11-04", 5, 1)]);
        Assert.Equal(["2026-11-03"], marked.Where(p => p.Worst).Select(p => p.Label));
        Assert.Equal(["2026-11-04"], marked.Where(p => p.Best).Select(p => p.Label));

        IReadOnlyList<ReportPeriod> one = ReportMath.MarkWorstAndBest([P("2026-11-01", 10, 1), P("2026-11-02", 0, 0)]);
        Assert.True(one[0].Worst);
        Assert.DoesNotContain(one, p => p.Best);
    }

    [Fact]
    public void Best_terminals_need_enough_runs_and_are_not_the_worst()
    {
        ReportTerminalRow T(string name, long matched, int runs) =>
            new(name, matched, matched, 1, runs, null, null, 0, 0, null);
        ReportTerminals t = ReportMath.RankTerminals([T("T1", 50, 10), T("T2", 0, 10), T("T3", 0, 1), T("T4", 5, 8), T("T5", 20, 10)], 2);
        Assert.Equal(["T1", "T5"], t.Worst.Select(r => r.Terminal));
        // Median runs 10, so at least 5: T3 was reported once and is not a best candidate.
        Assert.Equal(5, t.MinRunsForBest);
        Assert.Equal(["T2", "T4"], t.Best.Select(r => r.Terminal));
        Assert.Equal(5, t.Ranked);
    }

    [Fact]
    public void A_small_fleet_still_has_a_best_terminal()
    {
        ReportTerminalRow T(string name, long matched) => new(name, matched, matched, 1, 1, null, null, 0, 0, null);
        ReportTerminals t = ReportMath.RankTerminals([T("A", 800), T("B", 700), T("C", 400)], 10);
        Assert.Equal(["A", "B"], t.Worst.Select(r => r.Terminal));
        Assert.Equal(["C"], t.Best.Select(r => r.Terminal));
    }

    [Fact]
    public void Failure_shares_keep_four_decimals()
    {
        Assert.Equal(0.0032, ReportMath.Share(20, 6182));
        Assert.Equal(0.2963, ReportMath.Share(7589, 25611));
    }

    [Fact]
    public void Thresholds_fall_back_to_the_defaults()
    {
        ReportThresholds t = ReportThresholds.Parse("""{"eventsRatio":3,"failMin":5}""");
        Assert.Equal(3, t.EventsRatio);
        Assert.Equal(5, t.FailMin);
        Assert.Equal(ReportThresholds.Defaults.SlowRatio, t.SlowRatio);
        Assert.Equal(ReportThresholds.Defaults, ReportThresholds.Parse(null));
    }

    [Fact]
    public void Issues_sort_by_kind_then_biggest_change()
    {
        IReadOnlyList<ReportIssue> sorted = ReportMath.Sort(
        [
            new("missing_days", "w", "w", 2, 0, null, ""),
            new("terminal_spike", "w", "T1", 10, 5, 2, ""),
            new("terminal_spike", "w", "T2", 10, 0, null, ""),
            new("terminal_spike", "w", "T3", 50, 5, 10, ""),
            new("no_data", "v", "v", 0, 0, null, ""),
        ]);
        Assert.Equal(["v", "T2", "T3", "T1", "w"], sorted.Select(i => i.Subject));
    }
}
