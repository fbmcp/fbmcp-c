// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using Fbmcp.Api.Core.Configs;
using Fbmcp.Api.Core.Dashboards;

namespace Fbmcp.Api.Tests;

/// <summary>Measure tiles (docs/features/dashboards.md) and a workflow's views (docs/features/configs.md).</summary>
public class ViewTests
{
    private static (TileSpec? Spec, Dictionary<string, string[]> Errors) Tile(string json)
    {
        var errors = new Dictionary<string, string[]>();
        TileSpec? spec = TileSpecs.Parse(JsonNode.Parse(json), "", errors);
        return (spec is null ? null : TileSpecs.Check(spec, "", errors), errors);
    }

    [Fact]
    public void A_measures_tile_can_group_by_a_dimension_of_a_linked_workflow()
    {
        (TileSpec? s, Dictionary<string, string[]> errors) = Tile("""{"kind":"measures","title":"Grade per school","workflow":"g","measure":"grade","dimension":"school","dimensionWorkflow":"s"}""");
        Assert.Empty(errors);
        Assert.Equal(("s", TileAgg.Avg), (s!.DimensionWorkflow, s.Agg));
        Assert.Empty(Tile("""{"kind":"measures","title":"t","workflow":"g","measure":"grade","dimension":"school","dimensionWorkflow":"s","agg":"n","chart":"donut"}""").Errors);
    }

    [Fact]
    public void A_measures_tile_needs_no_range_and_fills_its_defaults()
    {
        (TileSpec? s, Dictionary<string, string[]> errors) = Tile("""{"kind":"measures","title":"Grades","workflow":"g","measure":"grade","dimension":"subject"}""");
        Assert.Empty(errors);
        Assert.Equal((TileAgg.Avg, 10), (s!.Agg, s.Limit));
        Assert.Equal(TileAgg.N, Tile("""{"kind":"measures","title":"Rows","workflow":"g","dimension":"@source","chart":"donut"}""").Spec!.Agg);
        Assert.Empty(Tile("""{"kind":"measureSpread","title":"S","workflow":"g","measure":"grade","dimension":"subject","value":"Math","range":"last_7d"}""").Errors);
        Assert.Empty(Tile("""{"kind":"measures","title":"G","workflow":"g","measure":"grade","dimension":"subject","chart":"spread"}""").Errors);
    }

    [Theory]
    [InlineData("""{"kind":"measures","title":"t","measure":"grade"}""", "workflow")]
    [InlineData("""{"kind":"measures","title":"t","workflow":"g","measure":"grade","chart":"pie"}""", "chart")]
    [InlineData("""{"kind":"measures","title":"t","workflow":"g","agg":"avg"}""", "agg")]
    [InlineData("""{"kind":"measures","title":"t","workflow":"g","dimension":"subject","chart":"spread"}""", "chart")]
    [InlineData("""{"kind":"measures","title":"t","workflow":"g","measure":"grade","agg":"sum","chart":"spread"}""", "chart")]
    [InlineData("""{"kind":"measures","title":"t","workflow":"g","measure":"grade","agg":"last"}""", "agg")]
    [InlineData("""{"kind":"measures","title":"t","workflow":"g","terminal":"T1"}""", "terminal")]
    [InlineData("""{"kind":"measures","title":"t","workflow":"g","measure":"grade","dimension":"school","dimensionWorkflow":"g"}""", "dimensionWorkflow")]
    [InlineData("""{"kind":"measures","title":"t","workflow":"g","dimension":"school","dimensionWorkflow":"s"}""", "measure")]
    [InlineData("""{"kind":"measures","title":"t","workflow":"g","measure":"grade","dimensionWorkflow":"s"}""", "dimension")]
    [InlineData("""{"kind":"measures","title":"t","workflow":"g","measure":"grade","dimension":"school","dimensionWorkflow":"s","agg":"sum"}""", "agg")]
    [InlineData("""{"kind":"measures","title":"t","workflow":"g","measure":"grade","dimension":"school","dimensionWorkflow":"s","chart":"spread"}""", "chart")]
    [InlineData("""{"kind":"measureSpread","title":"t","workflow":"g","measure":"grade","dimensionWorkflow":"s"}""", "dimensionWorkflow")]
    [InlineData("""{"kind":"measures","title":"t","workflows":["a","b"]}""", "workflows")]
    [InlineData("""{"kind":"measureSpread","title":"t","workflow":"g"}""", "measure")]
    [InlineData("""{"kind":"measureSpread","title":"t","workflow":"g","measure":"grade","dimension":"subject"}""", "value")]
    [InlineData("""{"kind":"measureSpread","title":"t","workflow":"g","measure":"grade","chart":"bar"}""", "chart")]
    [InlineData("""{"kind":"attribute","title":"t","range":"today","attr":"temp","agg":"median"}""", "agg")]
    [InlineData("""{"kind":"timeline","title":"t","range":"today","measure":"grade"}""", "measure")]
    public void A_wrong_measure_tile_names_the_field(string json, string field) => Assert.Contains(field, Tile(json).Errors.Keys);

    [Fact]
    public void A_pie_of_sums_adds_up()
    {
        Assert.Empty(Tile("""{"kind":"measures","title":"t","workflow":"g","measure":"amount","agg":"sum","chart":"pie"}""").Errors);
    }

    private static List<string> Views(string views)
    {
        var config = JsonNode.Parse("""
            {"schemaVersion":10,"id":"grades","dataset":{"shape":"measurements",
             "fields":{"grade":"measure","subject":"dimension","name":"personal","temp":"personal","student_id":"id"},
             "subject":{"field":"student_id","label":"Student"}}}
            """)!.AsObject();
        config["dataset"]!["views"] = JsonNode.Parse(views);
        var errors = new List<string>();
        WorkflowViews.Check("grades", config, errors);
        return errors;
    }

    [Fact]
    public void Good_views_pass()
    {
        Assert.Empty(Views("""[{"kind":"measures","title":"Students by grade","measure":"grade","dimension":"student_id","chart":"spread"}]"""));
        Assert.Empty(Views("""
            [{"kind":"measures","title":"Average grade per subject","measure":"grade","dimension":"subject","chart":"bar"},
             {"kind":"measureSpread","title":"Grades","measure":"grade"},
             {"kind":"measures","title":"Rows per workbook","dimension":"@source","chart":"donut"},
             {"kind":"timeline","title":"Rows over time"}]
            """));
    }

    [Theory]
    [InlineData("""[{"kind":"measures","title":"t","measure":"subject"}]""", "dataset.views[0].measure: 'subject' is not a measure")]
    [InlineData("""[{"kind":"measures","title":"t","dimension":"name"}]""", "dataset.views[0].dimension: 'name' is not a dimension")]
    [InlineData("""[{"kind":"attribute","title":"t","attr":"temp"}]""", "dataset.views[0].attr: 'temp' is personal")]
    [InlineData("""[{"kind":"measures","title":"t","workflow":"other"}]""", "dataset.views[0].workflow: a view belongs")]
    [InlineData("""[{"kind":"measures","title":"t","range":"today"}]""", "dataset.views[0].range: a view follows")]
    [InlineData("""[{"kind":"note","title":"t","note":"x"}]""", "dataset.views[0].kind: a view shows")]
    [InlineData("""[{"kind":"measures","title":"t","colour":"red"}]""", "dataset.views[0].colour: unknown field")]
    [InlineData("""{"kind":"measures"}""", "dataset.views must be an array")]
    public void Bad_views_say_why(string views, string error) =>
        Assert.Contains(Views(views), e => e.StartsWith(error, StringComparison.Ordinal));

    [Fact]
    public void At_most_20_views()
    {
        string many = "[" + string.Join(",", Enumerable.Repeat("""{"kind":"measures","title":"t"}""", 21)) + "]";
        Assert.Contains("dataset.views: at most 20 views", Views(many));
    }
}
