// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fbmcp.Api.Core.AutoReports;
using Fbmcp.Api.Core.ReportDocuments;

namespace Fbmcp.Api.Tests;

/// <summary>When automatic reports are due, what a workspace is, and how numbers read.</summary>
public class AutoReportTests
{
    private static readonly TimeSpan Grace = TimeSpan.FromHours(12);

    private static DateTimeOffset T(string s) => DateTimeOffset.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    private static DateOnly D(string s) => DateOnly.ParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string? Due(string cadence, string? newest, string now, LastMade? last = null) =>
        ReportCalendar.Due(cadence, newest is null ? null : T(newest), T(now), Grace, last) is { } d
            ? $"{d.Days.From:yyyy-MM-dd}..{d.Days.To:yyyy-MM-dd}{(d.NoData ? " no data" : "")}" : null;

    [Theory]
    [InlineData("daily", "2026-12-24", "2026-12-24", "2026-12-24", "2026-12-17")]
    [InlineData("weekly", "2026-12-24", "2026-12-21", "2026-12-27", "2026-12-14")]
    [InlineData("weekly", "2026-12-27", "2026-12-21", "2026-12-27", "2026-12-14")]
    [InlineData("weekly", "2026-12-21", "2026-12-21", "2026-12-27", "2026-12-14")]
    [InlineData("monthly", "2028-02-10", "2028-02-01", "2028-02-29", "2028-01-01")]
    public void A_period_is_a_day_a_monday_week_or_a_month(string cadence, string day, string from, string to, string comparedFrom)
    {
        ReportSpanDays p = ReportCalendar.PeriodOf(D(day), cadence);
        Assert.Equal((D(from), D(to)), (p.From, p.To));
        Assert.Equal(D(comparedFrom), ReportCalendar.ComparedWith(p, cadence).From);
    }

    [Fact]
    public void A_live_feed_gets_last_weeks_report_when_newer_data_came_or_the_grace_is_over()
    {
        var before = new LastMade(D("2026-12-07"), T("2026-12-14T00:10:00Z"), false);
        // Monday 21 December, one hour in: Sunday's files may still be on their way.
        Assert.Null(Due("weekly", "2026-12-20T22:00:00Z", "2026-12-21T01:00:00Z", before));
        // Data of the new week is here, so the old one is complete.
        Assert.Equal("2026-12-14..2026-12-20", Due("weekly", "2026-12-21T00:30:00Z", "2026-12-21T01:00:00Z", before));
        Assert.Equal("2026-12-14..2026-12-20", Due("weekly", "2026-12-20T22:00:00Z", "2026-12-21T12:00:00Z", before));
        Assert.Null(Due("weekly", "2026-12-23T00:00:00Z", "2026-12-24T00:00:00Z", new LastMade(D("2026-12-14"), T("2026-12-21T01:00:00Z"), false)));
    }

    [Fact]
    public void An_archive_gets_one_report_for_its_newest_period_and_no_empty_ones()
    {
        Assert.Equal("2025-05-12..2025-05-18", Due("weekly", "2025-05-15T23:00:00Z", "2026-12-24T10:00:00Z"));
        Assert.Null(Due("weekly", "2025-05-15T23:00:00Z", "2026-12-24T10:05:00Z", new LastMade(D("2025-05-12"), T("2026-12-24T10:00:00Z"), false)));
        Assert.Null(Due("weekly", null, "2026-12-24T10:00:00Z"));
    }

    [Fact]
    public void A_feed_that_stops_is_reported_once_and_starts_again_with_its_data()
    {
        var live = new LastMade(D("2026-11-30"), T("2026-12-07T00:10:00Z"), false);
        Assert.Null(Due("weekly", "2026-12-06T23:00:00Z", "2026-12-10T00:00:00Z", live));
        Assert.Equal("2026-12-07..2026-12-13 no data", Due("weekly", "2026-12-06T23:00:00Z", "2026-12-14T13:00:00Z", live));
        var said = new LastMade(D("2026-12-07"), T("2026-12-14T13:00:00Z"), true);
        Assert.Null(Due("weekly", "2026-12-06T23:00:00Z", "2026-12-28T13:00:00Z", said));
        // The missing files come late: that week gets its real report.
        Assert.Equal("2026-12-07..2026-12-13", Due("weekly", "2026-12-12T23:00:00Z", "2026-12-15T13:00:00Z", said));
        Assert.Equal("2026-12-21..2026-12-27", Due("weekly", "2026-12-28T01:00:00Z", "2026-12-28T13:00:00Z", said));
    }

    [Fact]
    public void Events_with_a_time_in_the_future_do_not_move_the_schedule()
    {
        Assert.Equal("2026-12-14..2026-12-20", Due("weekly", "2031-01-01T00:00:00Z", "2026-12-24T10:00:00Z"));
    }

    /// <summary>daph's automatic.spec.ts uses the same five: "Latest report" finds a report by this vertical and title.</summary>
    [Fact]
    public void A_workspace_has_the_name_the_portal_gives_it()
    {
        static JsonObject With(JsonObject dashboard) => new() { ["dashboard"] = dashboard };
        IReadOnlyList<ReportWorkspace> all = ReportWorkspace.Of(new Dictionary<string, JsonObject?>
        {
            ["errors"] = With(new JsonObject { ["title"] = " ATM fleet ", ["preset"] = "monitoring", ["role"] = "errors" }),
            ["crashes"] = With(new JsonObject { ["title"] = "ATM fleet", ["preset"] = "monitoring" }),
            ["plain"] = With(new JsonObject { ["title"] = "", ["preset"] = "monitoring" }),
            ["bare"] = null,
            ["unnamed"] = With(new JsonObject { ["title"] = "ATM fleet" }), // No vertical: its title does not count.
        });
        Assert.Equal([("ATM fleet", "monitoring"), ("bare", "monitoring"), ("plain", "monitoring"), ("unnamed", "monitoring")], all.Select(w => (w.Title, w.Preset)));
    }

    [Fact]
    public void Workflows_with_one_title_are_one_workspace_and_rules_only_workflows_need_company()
    {
        static JsonObject Dataset(string role, string? title) => new()
        {
            ["shape"] = "events",
            ["source"] = new JsonObject { ["label"] = "Terminal" },
            ["fields"] = new JsonObject { ["guest"] = "personal", ["fault"] = new JsonObject { ["role"] = "dimension", ["label"] = "Fault" } },
            ["dashboard"] = new JsonObject { ["preset"] = "monitoring", ["role"] = role, ["title"] = title, ["slots"] = new JsonObject { ["symptom"] = "fault", ["many"] = new JsonArray("fault", "guest") } },
        };
        IReadOnlyList<ReportWorkspace> all = ReportWorkspace.Of(new Dictionary<string, JsonObject?>
        {
            ["errors"] = Dataset("errors", "Terminals"),
            ["flows"] = Dataset("rules", "Terminals"),
            ["lonely-rules"] = Dataset("rules", "Alone"),
            ["plain"] = null,
        });
        Assert.Equal(["Terminals", "plain"], all.Select(w => w.Title));
        ReportWorkspace w = all[0];
        Assert.Equal(["errors", "flows"], w.Ids);
        Assert.Equal(["errors"], w.OfRoles(["crashes"]).Select(x => x.Id));
        Assert.Equal("Terminal", w.EntityLabel);
        Assert.Equal(["fault", "guest"], w.Workflows[0].Slot("many"));
        Assert.False(w.Workflows[0].MayShow("guest"));
        Assert.Equal("Fault", w.Workflows[0].Field("fault").Label);
    }

    [Fact]
    public void Every_shipped_recipe_reads_and_a_wrong_one_is_refused()
    {
        Assert.Contains("monitoring", ReportRecipe.Shipped.Keys);
        Assert.Throws<JsonException>(() => ReportRecipe.Parse("""{ "preset": "x", "sections": [ { "kind": "horoscope" } ] }"""));
        Assert.Throws<JsonException>(() => ReportRecipe.Parse("""{ "preset": "x", "sections": [ { "kind": "rules", "headding": "x" } ] }"""));
    }

    [Theory]
    [InlineData(0.784, "percent", "ratio", "avg", "78.4%")]
    [InlineData(78.4, "percent", "percent", "avg", "78.4%")]
    [InlineData(1234567.2, "currency", "EUR", "sum", "1,234,567 EUR")]
    [InlineData(12.345, "", null, "avg", "12.3")]
    public void Values_read_like_their_format(double v, string format, string? unit, string agg, string expected) =>
        Assert.Equal(expected, ReportWords.Value(v, new ReportField("f", "F", format, unit, agg)));

    [Fact]
    public void Words_are_plain()
    {
        Assert.Equal("118 hours", ReportWords.Length(118 * 3_600_000L));
        Assert.Equal("35 minutes", ReportWords.Length(35 * 60_000L));
        Assert.Equal("under 0.1%", ReportWords.Share(0.0004));
        Assert.Equal("+1,200%", ReportWords.Change(1200));
        Assert.Equal("unchanged", ReportWords.Change(0.2));
        Assert.Equal(("properties", "ATMs", "terminals"), (ReportWords.Many("Property"), ReportWords.Many("ATM"), ReportWords.Many("Terminal")));
        Assert.Equal("28 Apr – 4 May 2025", new ReportSpanDays(D("2025-04-28"), D("2025-05-04")).Words);
        Assert.Equal("12–18 May 2025", new ReportSpanDays(D("2025-05-12"), D("2025-05-18")).Words);
        Assert.DoesNotContain("**", ReportWords.Plain("a ** b\nc"));
    }

    [Fact]
    public void Facts_keep_whole_lines_and_leave_ai_text_out()
    {
        ReportBlock[] blocks =
        [
            new() { Type = "heading", Text = "Summary" }, new() { Type = "text", Text = "**12 outages.**" },
            new() { Type = "text", Text = "written by a model", Ai = true },
            new() { Type = "table", Columns = ["Terminal", "Errors"], Rows = [["T1", "1,204"]] },
        ];
        Assert.Equal("Summary\n**12 outages.**\nTerminal | Errors\nT1 | 1,204", ReportWords.Facts(blocks, 1000));
        Assert.Equal("Summary\n**12 outages.**\nTerminal | Errors", ReportWords.Facts(blocks, 47));
    }
}
