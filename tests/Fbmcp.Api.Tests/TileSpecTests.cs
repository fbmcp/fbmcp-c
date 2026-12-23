// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using Fbmcp.Api.Core.Dashboards;

namespace Fbmcp.Api.Tests;

public class TileSpecTests
{
    private static (TileSpec? Spec, Dictionary<string, string[]> Errors) Run(string json)
    {
        var errors = new Dictionary<string, string[]>();
        TileSpec? spec = TileSpecs.Parse(JsonNode.Parse(json), "", errors);
        return (spec is null ? null : TileSpecs.Check(spec, "", errors), errors);
    }

    [Fact]
    public void A_total_with_a_relative_range_is_valid()
    {
        (TileSpec? s, Dictionary<string, string[]> errors) = Run("""{"kind":"total","title":" Errors ","range":"LAST_7D","compare":"previousPeriod"}""");
        Assert.Empty(errors);
        Assert.Equal(TileKind.Total, s!.Kind);
        Assert.Equal("Errors", s.Title);
        Assert.Equal("last_7d", s.Range);
        Assert.Null(s.Limit);
    }

    [Fact]
    public void Defaults_are_filled_in()
    {
        Assert.Equal(10, Run("""{"kind":"terminals","title":"t","range":"today"}""").Spec!.Limit);
        Assert.Equal(8, Run("""{"kind":"timeline","title":"t","range":"today"}""").Spec!.Limit);
        Assert.Equal(TileAgg.Avg, Run("""{"kind":"attribute","title":"t","range":"today","attr":"temp"}""").Spec!.Agg);
    }

    [Theory]
    [InlineData("""{"kind":"timeline","title":"t","range":"today","chart":"line"}""")]
    [InlineData("""{"kind":"timeline","title":"t","range":"today","by":"terminal","chart":"heatmap"}""")]
    [InlineData("""{"kind":"categoryTrend","title":"t","range":"today","category":"fault","chart":"area"}""")]
    [InlineData("""{"kind":"terminals","title":"t","range":"today","chart":"pie"}""")]
    [InlineData("""{"kind":"categories","title":"t","range":"today","category":"fault","chart":"donut"}""")]
    [InlineData("""{"kind":"attribute","title":"t","range":"today","attr":"temp","chart":"histogram"}""")]
    [InlineData("""{"kind":"total","title":"t","range":"today","chart":"number"}""")]
    [InlineData("""{"kind":"ruleOutcomes","title":"t","range":"today","workflow":"atm","rule":"payment","chart":"donut"}""")]
    [InlineData("""{"kind":"ruleDurations","title":"t","range":"today","workflow":"atm","rule":"card-read","terminal":"T1","chart":"area"}""")]
    public void A_chart_that_fits_the_kind_is_valid(string json) => Assert.Empty(Run(json).Errors);

    [Fact]
    public void A_chart_that_does_not_fit_says_which_do()
    {
        Dictionary<string, string[]> errors = Run("""{"kind":"terminals","title":"t","range":"today","chart":"line"}""").Errors;
        Assert.Equal("for terminals: one of bar, pie, donut, histogram, table", Assert.Single(errors["chart"]));
    }

    [Theory]
    [InlineData("""{"kind":"pie","title":"t","range":"today"}""", "kind")]
    [InlineData("""{"kind":"coverage","title":"t"}""", "kind")]
    [InlineData("""{"kind":"total","title":"t","range":"today","colour":"red"}""", "colour")]
    [InlineData("""{"kind":"total","title":"","range":"today"}""", "title")]
    [InlineData("""{"kind":"total","title":"t"}""", "range")]
    [InlineData("""{"kind":"total","title":"t","range":"last_month"}""", "range")]
    [InlineData("""{"kind":"total","title":"t","range":"last_400d"}""", "range")]
    [InlineData("""{"kind":"total","title":"t","range":"today","from":"2026-01-01T00:00:00Z"}""", "range")]
    [InlineData("""{"kind":"total","title":"t","from":"2026-02-01T00:00:00Z","to":"2026-01-01T00:00:00Z"}""", "to")]
    [InlineData("""{"kind":"total","title":"t","range":"today","by":"terminal"}""", "by")]
    [InlineData("""{"kind":"timeline","title":"t","range":"today","compare":"previousPeriod"}""", "compare")]
    [InlineData("""{"kind":"categories","title":"t","range":"today"}""", "category")]
    [InlineData("""{"kind":"categories","title":"t","range":"today","category":"symptom","terminal":"T1"}""", "terminal")]
    [InlineData("""{"kind":"attribute","title":"t","range":"today","attr":"bad name"}""", "attr")]
    [InlineData("""{"kind":"terminals","title":"t","range":"today","limit":50}""", "limit")]
    [InlineData("""{"kind":"total","title":"t","range":"today","limit":5}""", "limit")]
    [InlineData("""{"kind":"total","title":"t","range":"today","chart":"pie"}""", "chart")]
    [InlineData("""{"kind":"attribute","title":"t","range":"today","attr":"temp","chart":"pie"}""", "chart")]
    [InlineData("""{"kind":"terminals","title":"t","range":"today","chart":"heatmap"}""", "chart")]
    [InlineData("""{"kind":"timeline","title":"t","range":"today","chart":"radar"}""", "chart")]
    [InlineData("""{"kind":"ruleOutcomes","title":"t","range":"today","workflow":"atm"}""", "rule")]
    [InlineData("""{"kind":"ruleOutcomes","title":"t","range":"today","workflow":"atm","rule":"Pay Ment"}""", "rule")]
    [InlineData("""{"kind":"ruleDurations","title":"t","range":"today","rule":"payment"}""", "workflow")]
    [InlineData("""{"kind":"timeline","title":"t","range":"today","rule":"payment"}""", "rule")]
    [InlineData("""{"kind":"ruleDurations","title":"t","range":"today","workflow":"atm","rule":"payment","chart":"pie"}""", "chart")]
    [InlineData("""{"kind":"ruleOutcomes","title":"t","range":"today","workflow":"atm","rule":"payment","limit":5}""", "limit")]
    [InlineData("""{"kind":"ruleOutcomes","title":"t","range":"today","workflow":"atm","rule":"payment","text":"x"}""", "text")]
    [InlineData("""{"kind":"note","title":"t"}""", "note")]
    [InlineData("""{"kind":"agents","title":"t","range":"today"}""", "range")]
    [InlineData("""{"kind":"agents","title":"t","workflow":"atm"}""", "workflow")]
    [InlineData("""{"kind":"runs","title":"t","terminal":"T1"}""", "terminal")]
    [InlineData("""{"kind":"attention","title":"t","chart":"table"}""", "chart")]
    [InlineData("""{"kind":"title","title":"t"}""", "kind")]
    public void Wrong_specs_name_the_field(string json, string field)
    {
        (_, Dictionary<string, string[]> errors) = Run(json);
        Assert.True(errors.ContainsKey(field), string.Join("; ", errors.Select(e => $"{e.Key}: {string.Join(",", e.Value)}")));
    }

    [Fact]
    public void A_rule_tile_has_no_limit_by_default()
    {
        (TileSpec? s, Dictionary<string, string[]> errors) =
            Run("""{"kind":"ruleDurations","title":"t","range":"last_7d","workflow":"atm","rule":"payment"}""");
        Assert.Empty(errors);
        Assert.Equal(TileKind.RuleDurations, s!.Kind);
        Assert.Equal("payment", s.Rule);
        Assert.Null(s.Limit);
        Assert.Null(s.Agg);
    }

    [Fact]
    public void Pace_ratio_and_same_period_last_year_specs_validate()
    {
        (TileSpec? pace, var paceErr) = Run("""{"kind":"pace","title":"Booking pace","workflow":"hotel-bookings","measure":"room_revenue","lookbackDays":30}""");
        Assert.Empty(paceErr);
        Assert.Equal(TileKind.Pace, pace!.Kind);
        Assert.Equal(30, pace.LookbackDays);

        (TileSpec? ratio, var ratioErr) = Run("""{"kind":"query","title":"Weighted ADR","workflow":"hotel-pnl","measure":"rev_rooms","denominator":"rooms_sold","agg":"ratio"}""");
        Assert.Empty(ratioErr);
        Assert.Equal(TileAgg.Ratio, ratio!.Agg);
        Assert.Equal("rooms_sold", ratio.Denominator);

        (_, var badRatio) = Run("""{"kind":"query","title":"Weighted ADR","workflow":"hotel-pnl","measure":"rev_rooms","agg":"ratio"}""");
        Assert.True(badRatio.ContainsKey("denominator"));

        (TileSpec? yoy, var yoyErr) = Run("""{"kind":"total","title":"YoY bookings","range":"last_30d","compare":"samePeriodLastYear"}""");
        Assert.Empty(yoyErr);
        Assert.Equal(TileCompare.SamePeriodLastYear, yoy!.Compare);

        (TileSpec? multiYear, var myErr) = Run("""{"kind":"query","title":"3-year trend","workflow":"hotel-pnl","measure":"total_revenue","agg":"sum","from":"2024-01-01T00:00:00Z","to":"2026-12-31T00:00:00Z"}""");
        Assert.Empty(myErr);
        Assert.NotNull(multiYear);
    }

    [Fact]
    public void Dashboard_errors_point_at_the_tile()
    {
        var errors = new Dictionary<string, string[]>();
        var good = new TileSpec { Kind = TileKind.Total, Title = "a", Range = "today" };
        DashboardService.Check("Mine", [new("a", 1, good), new("a", 13, good with { Range = "soon" })], errors);
        Assert.Equal(["tiles[1].id", "tiles[1].spec.range", "tiles[1].width"], errors.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Filters_that_set_nothing_are_null()
    {
        var errors = new Dictionary<string, string[]>();
        Assert.Null(DashboardService.CheckFilters(null, errors));
        Assert.Null(DashboardService.CheckFilters(new DashboardFilters { Workflow = " ", Terminal = "" }, errors));
        Assert.Empty(errors);
    }

    [Fact]
    public void Filters_are_trimmed_and_their_range_lower_cased()
    {
        var errors = new Dictionary<string, string[]>();
        DashboardFilters? f = DashboardService.CheckFilters(new DashboardFilters { Range = " Last_24H ", Terminal = " T-013 " }, errors);
        Assert.Empty(errors);
        Assert.Equal("last_24h", f!.Range);
        Assert.Equal("T-013", f.Terminal);
        Assert.Null(f.Workflow);
    }

    [Theory]
    [InlineData("soon", null, null, "filters.range")]
    [InlineData("last_7d", "2026-11-01T00:00:00Z", "2026-11-02T00:00:00Z", "filters.range")]
    [InlineData(null, "2026-11-02T00:00:00Z", "2026-11-01T00:00:00Z", "filters.to")]
    [InlineData(null, "2026-11-01T00:00:00Z", null, "filters.to")]
    public void Wrong_filters_name_the_field(string? range, string? from, string? to, string field)
    {
        var errors = new Dictionary<string, string[]>();
        DashboardService.CheckFilters(new DashboardFilters
        {
            Range = range,
            From = from is null ? null : DateTimeOffset.Parse(from, System.Globalization.CultureInfo.InvariantCulture),
            To = to is null ? null : DateTimeOffset.Parse(to, System.Globalization.CultureInfo.InvariantCulture),
        }, errors);
        Assert.Contains(field, errors.Keys);
    }

    [Theory]
    [InlineData("""{"kind":"attention","title":"Needs attention","workflow":"atm"}""")]
    [InlineData("""{"kind":"runs","title":"Runs"}""")]
    [InlineData("""{"kind":"agents","title":"Agents"}""")]
    [InlineData("""{"kind":"note","title":"Read me","note":"Call the branch before restarting T-013."}""")]
    public void Status_and_note_tiles_need_no_range(string json) => Assert.Empty(Run(json).Errors);

    [Fact]
    public void Attention_and_runs_show_8_items_by_default()
    {
        Assert.Equal(8, Run("""{"kind":"runs","title":"Runs"}""").Spec!.Limit);
        Assert.Equal(5, Run("""{"kind":"attention","title":"a","limit":5}""").Spec!.Limit);
        Assert.Null(Run("""{"kind":"agents","title":"a"}""").Spec!.Limit);
    }

    [Fact]
    public void A_folder_is_trimmed_and_at_most_40_characters()
    {
        var errors = new Dictionary<string, string[]>();
        Assert.Null(DashboardService.CheckFolder(null, errors));
        Assert.Null(DashboardService.CheckFolder("  ", errors));
        Assert.Equal("Branch Nord", DashboardService.CheckFolder("  Branch   Nord ", errors));
        Assert.Empty(errors);
        DashboardService.CheckFolder(new string('x', 41), errors);
        Assert.Contains("folder", errors.Keys);
        errors.Clear();
        DashboardService.CheckFolder("a\u0007b", errors);
        Assert.Contains("folder", errors.Keys);
    }

    [Fact]
    public void A_note_may_be_longer_than_a_line_under_the_title()
    {
        string text = new('x', 1500);
        Assert.Empty(Run($$"""{"kind":"note","title":"t","note":"{{text}}"}""").Errors);
        Assert.Contains("note", Run($$"""{"kind":"total","title":"t","range":"today","note":"{{text}}"}""").Errors.Keys);
    }

    [Theory]
    [InlineData("""{"kind":"total","title":"t","range":"today","workflows":["atm","net"]}""")]
    [InlineData("""{"kind":"timeline","title":"t","range":"today","workflows":["atm","net"],"by":"workflow"}""")]
    [InlineData("""{"kind":"terminals","title":"t","range":"today","workflows":["atm","net","printer"]}""")]
    [InlineData("""{"kind":"workflows","title":"t","range":"today","workflows":["atm","net"]}""")]
    [InlineData("""{"kind":"attention","title":"t","workflows":["atm","net"]}""")]
    [InlineData("""{"kind":"runs","title":"t","workflows":["atm","net"]}""")]
    public void Tiles_that_add_up_or_list_workflows_take_several(string json) => Assert.Empty(Run(json).Errors);

    [Theory]
    [InlineData("""{"kind":"total","title":"t","range":"today","workflows":["atm"]}""", "2-20 workflow ids")]
    [InlineData("""{"kind":"total","title":"t","range":"today","workflows":[]}""", "2-20 workflow ids")]
    [InlineData("""{"kind":"total","title":"t","range":"today","workflows":["atm"," atm "]}""", "atm is named twice")]
    [InlineData("""{"kind":"total","title":"t","range":"today","workflows":["atm",""]}""", "each workflow id 1-128 characters")]
    [InlineData("""{"kind":"total","title":"t","range":"today","workflow":"atm","workflows":["atm","net"]}""", "not both")]
    [InlineData("""{"kind":"categories","title":"t","range":"today","category":"fault","workflows":["atm","net"]}""", "categories tiles show one workflow")]
    [InlineData("""{"kind":"attribute","title":"t","range":"today","attr":"temp","workflows":["atm","net"]}""", "attribute tiles show one workflow")]
    [InlineData("""{"kind":"ruleOutcomes","title":"t","range":"today","rule":"payment","workflows":["atm","net"]}""", "ruleOutcomes tiles show one workflow")]
    [InlineData("""{"kind":"agents","title":"t","workflows":["atm","net"]}""", "agents tiles have no workflow")]
    public void Wrong_workflow_sets_say_why(string json, string because)
    {
        Dictionary<string, string[]> errors = Run(json).Errors;
        Assert.Contains(because, Assert.Single(errors["workflows"]), StringComparison.Ordinal);
    }

    [Fact]
    public void Workflow_sets_are_trimmed_and_a_set_of_21_is_too_many()
    {
        Assert.Equal(["atm", "net"], Run("""{"kind":"total","title":"t","range":"today","workflows":[" atm","net "]}""").Spec!.Workflows);
        string many = string.Join(",", Enumerable.Range(1, 21).Select(i => $"\"w{i}\""));
        Assert.Contains("workflows", Run($$"""{"kind":"total","title":"t","range":"today","workflows":[{{many}}]}""").Errors.Keys);
    }

    [Fact]
    public void Filters_take_a_set_of_workflows_or_one_not_both()
    {
        var errors = new Dictionary<string, string[]>();
        DashboardFilters? f = DashboardService.CheckFilters(new DashboardFilters { Workflows = [" atm", "net"] }, errors);
        Assert.Empty(errors);
        Assert.Equal(["atm", "net"], f!.Workflows);

        DashboardService.CheckFilters(new DashboardFilters { Workflow = "atm", Workflows = ["atm", "net"] }, errors);
        Assert.Contains("not both", Assert.Single(errors["filters.workflows"]), StringComparison.Ordinal);

        errors.Clear();
        DashboardService.CheckFilters(new DashboardFilters { Workflows = ["atm"] }, errors);
        Assert.Contains("2-20", Assert.Single(errors["filters.workflows"]), StringComparison.Ordinal);

        errors.Clear();
        Assert.Null(DashboardService.CheckFilters(new DashboardFilters { Workflows = [] }, errors));
        Assert.Empty(errors);
    }

    [Fact]
    public void A_workflows_tile_shows_every_workflow_as_a_heatmap()
    {
        var ok = Run("""{"kind":"workflows","title":"All workflows","range":"last_7d","terminal":"T-01"}""");
        Assert.Empty(ok.Errors);
        Assert.Equal(TileKind.Workflows, ok.Spec!.Kind);
        Assert.Equal(10, ok.Spec.Limit);
        Assert.Empty(Run("""{"kind":"workflows","title":"w","range":"today","chart":"heatmap","limit":20}""").Errors);
        Assert.Contains("workflow", Run("""{"kind":"workflows","title":"w","range":"today","workflow":"atm"}""").Errors.Keys);
        Assert.Contains("chart", Run("""{"kind":"workflows","title":"w","range":"today","chart":"bar"}""").Errors.Keys);
        Assert.Contains("range", Run("""{"kind":"workflows","title":"w"}""").Errors.Keys);
    }

    [Fact]
    public void Query_tiles_filters_seriesBy_and_attribute_sum_are_checked()
    {
        Assert.Empty(Run("""{"kind":"attribute","title":"Revenue","range":"last_7d","attr":"amount","agg":"sum","seriesBy":"region","filters":[{"field":"status","op":"eq","value":"ok"}]}""").Errors);
        Assert.Empty(Run("""{"kind":"query","title":"Revenue by region","workflow":"sales","measure":"amount","agg":"sum","groupBy":["region"],"chart":"bar","filters":[{"field":"amount","op":"range","min":10}]}""").Errors);
        Assert.Empty(Run("""{"kind":"query","title":"Cross","workflows":["sales","refunds"],"agg":"n","groupBy":["@time","@source"]}""").Errors);

        Assert.Contains("seriesBy", Run("""{"kind":"total","title":"t","range":"today","seriesBy":"region"}""").Errors.Keys);
        Assert.Contains("filters", Run("""{"kind":"total","title":"t","range":"today","filters":[{"field":"region","op":"eq","value":"x"}]}""").Errors.Keys);
        Assert.Contains("filters[0].op", Run("""{"kind":"query","title":"q","workflow":"sales","filters":[{"field":"region","op":"like","value":"x"}]}""").Errors.Keys);
        Assert.Contains("groupBy", Run("""{"kind":"query","title":"q","workflow":"sales","groupBy":["a","b","c"]}""").Errors.Keys);
    }

    [Fact]
    public void Attention_and_workflows_tiles_may_override_thresholds()
    {
        (TileSpec? spec, Dictionary<string, string[]> errors) = Run("""{"kind":"attention","title":"a","thresholds":{"failRatio":3,"slowMin":0}}""");
        Assert.Empty(errors);
        Assert.Equal(2, spec!.Thresholds!.Count);
        Assert.Empty(Run("""{"kind":"workflows","title":"w","range":"today","thresholds":{"eventsRatio":4}}""").Errors);
        Assert.Null(Run("""{"kind":"attention","title":"a","thresholds":{}}""").Spec!.Thresholds);

        Assert.Contains("thresholds", Run("""{"kind":"total","title":"t","range":"today","thresholds":{"eventsRatio":2}}""").Errors.Keys);
        Assert.Contains("thresholds.colour", Run("""{"kind":"attention","title":"a","thresholds":{"colour":1}}""").Errors.Keys);
        Assert.Contains("thresholds.eventsRatio", Run("""{"kind":"attention","title":"a","thresholds":{"eventsRatio":0.5}}""").Errors.Keys);
        Assert.Contains("thresholds.failRatio", Run("""{"kind":"workflows","title":"w","range":"today","thresholds":{"failRatio":2}}""").Errors.Keys);
        Assert.Contains("thresholds", Run("""{"kind":"attention","title":"a","thresholds":3}""").Errors.Keys);
    }
}
