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
    public void A_chart_that_fits_the_kind_is_valid(string json) => Assert.Empty(Run(json).Errors);

    [Fact]
    public void A_chart_that_does_not_fit_says_which_do()
    {
        Dictionary<string, string[]> errors = Run("""{"kind":"terminals","title":"t","range":"today","chart":"line"}""").Errors;
        Assert.Equal("for terminals: one of bar, pie, donut, histogram, table", Assert.Single(errors["chart"]));
    }

    [Theory]
    [InlineData("""{"kind":"pie","title":"t","range":"today"}""", "kind")]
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
    public void Wrong_specs_name_the_field(string json, string field)
    {
        (_, Dictionary<string, string[]> errors) = Run(json);
        Assert.True(errors.ContainsKey(field), string.Join("; ", errors.Select(e => $"{e.Key}: {string.Join(",", e.Value)}")));
    }

    [Fact]
    public void Dashboard_errors_point_at_the_tile()
    {
        var errors = new Dictionary<string, string[]>();
        var good = new TileSpec { Kind = TileKind.Total, Title = "a", Range = "today" };
        DashboardService.Check("Mine", [new("a", 1, good), new("a", 13, good with { Range = "soon" })], errors);
        Assert.Equal(["tiles[1].id", "tiles[1].spec.range", "tiles[1].width"], errors.Keys.Order(StringComparer.Ordinal));
    }
}
