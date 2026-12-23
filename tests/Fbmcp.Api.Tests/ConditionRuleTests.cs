// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using Fbmcp.Api.Core.Rules;

namespace Fbmcp.Api.Tests;

/// <summary>Condition rules, their wording and the numbers of a rule's section (docs/features/rules.md).</summary>
public class ConditionRuleTests
{
    private static ConditionSpec Spec(string json) => ConditionSpec.Read(JsonNode.Parse(json))!;

    private static readonly long Day0 = ConditionRule.IndexOf("day", new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero)); // A Monday.

    /// <summary>One value per day from Monday 1 June 2026; null is a day without data.</summary>
    private static Dictionary<long, double> Days(params double?[] values) =>
        values.Select((v, i) => (v, i)).Where(x => x.v is not null).ToDictionary(x => Day0 + x.i, x => x.v!.Value);

    private static (long First, long Last, int Buckets, int Missing, bool Open)[] Run(string json, Dictionary<long, double> values) =>
        [.. ConditionRule.Evaluate(Spec(json), values).Select(c => (c.First - Day0, c.Last - Day0, c.Buckets, c.Missing, c.Open))];

    private const string Low = """{ "name": "quiet", "field": "v", "start": { "op": "below", "value": 40 } }""";
    private const string LowUntil70 = """{ "name": "quiet", "field": "v", "start": { "op": "below", "value": 40 }, "end": { "op": "above", "value": 70 } }""";

    [Fact]
    public void A_case_lasts_until_the_limit_no_longer_holds_or_the_end_limit_is_passed()
    {
        Dictionary<long, double> values = Days(50, 30, 50, 80, 50);
        Assert.Equal([(1L, 1L, 1, 0, false)], Run(Low, values));
        // 50 is above the start limit but not above the end limit, so the same case goes on.
        Assert.Equal([(1L, 2L, 2, 0, false)], Run(LowUntil70, values));
    }

    [Fact]
    public void A_case_the_data_does_not_see_the_end_of_is_open()
    {
        Assert.Equal([(1L, 2L, 2, 0, true)], Run(Low, Days(50, 30, 20)));
    }

    [Fact]
    public void Days_without_data_are_missing_never_zero()
    {
        Assert.Empty(Run(Low, Days(50, null, 50)));
        Assert.Equal([(0L, 2L, 2, 1, false)], Run(Low, Days(30, null, 30, 50)));
        // Too long without data: nothing is known about it, so the case ends and a new one starts.
        Assert.Equal([(0L, 0L, 1, 1, false), (5L, 5L, 1, 0, true)], Run(Low, Days(30, null, null, null, null, 30)));
    }

    [Fact]
    public void Short_cases_do_not_count()
    {
        string json = """{ "name": "quiet", "field": "v", "minBuckets": 2, "start": { "op": "below", "value": 40 } }""";
        Assert.Equal([(2L, 3L, 2, 0, false)], Run(json, Days(30, 50, 30, 30, 50)));
    }

    [Fact]
    public void Days_the_rule_does_not_watch_do_not_break_a_case()
    {
        // Saturday and Sunday are days 5, 6, 12 and 13.
        string json = """{ "name": "quiet", "field": "v", "weekdays": ["sat", "sun"], "start": { "op": "below", "value": 40 } }""";
        Assert.Equal([(5L, 12L, 3, 0, false)], Run(json, Days(10, 10, 10, 10, 10, 30, 30, 90, 90, 90, 90, 90, 30, 60)));
    }

    [Fact]
    public void The_usual_value_is_the_median_of_the_days_before_and_unknown_at_first()
    {
        string json = """{ "name": "busy", "field": "v", "usualDays": 6, "start": { "op": "above", "value": 2, "compareTo": "usual" } }""";
        Assert.Equal([(4L, 4L, 1, 0, false)], Run(json, Days(100, 10, 10, 10, 25, 10)));
    }

    [Fact]
    public void Last_year_compares_the_same_dates_and_is_unknown_without_them()
    {
        ConditionSpec spec = Spec("""{ "name": "less", "field": "v", "bucket": "month", "start": { "op": "below", "value": 1, "compareTo": "lastYear" } }""");
        long m = ConditionRule.IndexOf("month", new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var values = new Dictionary<long, double> { [m] = 10, [m + 1] = 10, [m + 12] = 9, [m + 13] = 11 };
        ConditionCase c = Assert.Single(ConditionRule.Evaluate(spec, values));
        Assert.Equal((m + 12, 1, false), (c.First, c.Buckets, c.Open));
    }

    [Fact]
    public void A_config_that_cannot_be_evaluated_is_not_a_rule()
    {
        Assert.Null(ConditionSpec.Read(JsonNode.Parse("""{ "name": "x", "start": { "op": "below", "value": 1 } }""")));
        Assert.Null(ConditionSpec.Read(JsonNode.Parse("""{ "name": "x", "field": "v" }""")));
        Assert.Null(ConditionSpec.Read(JsonNode.Parse("""{ "name": "x", "field": "v", "start": { "op": "near", "value": 1 } }""")));
    }

    [Fact]
    public void Every_bucket_starts_where_its_number_says()
    {
        foreach (string bucket in new[] { "hour", "day", "month" })
        {
            long i = ConditionRule.IndexOf(bucket, new DateTimeOffset(2024, 2, 29, 13, 5, 0, TimeSpan.Zero));
            Assert.Equal(i, ConditionRule.IndexOf(bucket, ConditionRule.StartOf(bucket, i)));
        }
        Assert.Equal(ConditionRule.IndexOf("month", new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero)), ConditionRule.Parse("month", "2026-12"));
    }

    [Fact]
    public void Wording_has_a_plain_default_for_everything()
    {
        RuleDisplay d = RuleDisplay.Default("out-of-service");
        Assert.Equal(("Out of service", "case", "cases", "trend"), (d.Question, d.CaseOne, d.CaseMany, d.Layout));
        Assert.True(d.IsBad("failed") && d.IsBad("timeout"));
        Assert.False(d.IsBad("completed") || d.IsBad("open") || d.CaseIsProblem);
    }

    [Fact]
    public void An_open_case_means_what_a_finished_one_means()
    {
        RuleDisplay d = RuleDisplay.Read(JsonNode.Parse("""{ "outcomes": { "completed": { "tone": "bad" }, "failed": { "hide": true } } }"""), "x", null, false, null);
        Assert.True(d.CaseIsProblem && d.IsBad("open") && d.IsHidden("failed"));
        Assert.False(d.IsBad("failed"));
        // Repeated or not repeated: a share, not a list of problems.
        Assert.False(RuleDisplay.Read(JsonNode.Parse("""{ "outcomes": { "completed": { "tone": "bad" }, "timeout": { "tone": "good" } } }"""), "x", null, false, null).CaseIsProblem);
    }

    private static readonly DateTimeOffset T0 = new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);

    private static RuleCase Case(double startHour, double? hours, string outcome = "completed", string? group = "A", double? impact = null, double? from = null) =>
        new(T0.AddHours(startHour), hours is { } h ? (long)(h * 3_600_000) : null, outcome, group, group, null, impact, from, null, 0, null,
            new Dictionary<string, string?>());

    private static RuleDisplay Display(string json) => RuleDisplay.Read(JsonNode.Parse(json), "x", null, false, null, "duration");

    [Fact]
    public void Time_is_counted_inside_the_range_only()
    {
        RuleDisplay d = Display("""{ "splitBy": "terminal", "outcomes": { "completed": { "tone": "bad" } } }""");
        var watched = new Dictionary<string, RuleWatched> { ["A"] = new(T0, T0.AddHours(100)), ["B"] = new(T0, T0.AddHours(50)) };
        RuleResult r = RuleResultMath.Build([Case(5, 10), Case(20, 2), Case(40, 5), Case(1, 2)], d, watched, T0.AddHours(10), T0.AddHours(30), 10, 10);

        Assert.Equal((2L, 7L * 3_600_000, 7L * 3_600_000, 40L * 3_600_000), (r.Total.Cases, r.Total.TotalMs, r.Total.BadMs, r.Total.WatchedMs));
        // A group that was watched without a case is a result too.
        Assert.Equal([("A", 2L), ("B", 0L)], r.Groups.Select(g => (g.Key!, g.Cases)));
        Assert.Equal(7L * 3_600_000, r.Trend.Sum(p => p.TotalMs));
        Assert.Equal(2, r.Trend.Sum(p => p.Cases));
        Assert.Equal(T0.AddHours(5), r.Items[0].Start); // The longest first.
    }

    [Fact]
    public void Hidden_outcomes_and_short_cases_are_left_out()
    {
        RuleDisplay d = Display("""{ "minLength": "1h", "outcomes": { "failed": { "hide": true } } }""");
        RuleResult r = RuleResultMath.Build([Case(0, 0.5), Case(1, 2), Case(4, 3, "failed"), Case(8, null, "timeout")], d,
            new Dictionary<string, RuleWatched>(), null, null, 10, 10);
        Assert.Equal((1L, 7_200_000L), (r.Total.Cases, r.Total.TotalMs));
    }

    [Fact]
    public void A_change_gives_the_median_percentage_and_how_many_went_down()
    {
        RuleDisplay d = Display("""{ "impact": { "label": "Price", "kind": "change", "field": "b", "from": "a" } }""");
        RuleResult r = RuleResultMath.Build([Case(0, 1, impact: 10, from: 100), Case(1, 1, impact: -50, from: 100), Case(2, 1, impact: 60, from: 200), Case(3, 1)],
            d, new Dictionary<string, RuleWatched>(), null, null, 10, 10);
        Assert.Equal("change", d.Layout);
        Assert.Equal((3L, 1L, 0.1), (r.Total.Impact!.Count, r.Total.Impact.Below, r.Total.Impact.MedianPct));
    }

    [Fact]
    public void No_cases_and_no_data_give_an_empty_answer()
    {
        RuleResult r = RuleResultMath.Build([], Display("{}"), new Dictionary<string, RuleWatched>(), null, null, 10, 10);
        Assert.Equal((0L, 0, 0), (r.Total.Cases, r.Trend.Count, r.Items.Count));
    }
}
