// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using Fbmcp.Api.Core.Configs;
using Fbmcp.Api.Core.Dashboards;

namespace Fbmcp.Api.Tests;

/// <summary>A measures tile must read fields its workflow has (docs/features/dashboards.md).</summary>
public class TileFieldTests
{
    private static readonly Dictionary<string, JsonObject?> Datasets = new()
    {
        ["school-grades"] = JsonNode.Parse("""{"fields":{"grade":"measure","studytime":"dimension","student_id":"id"},"subject":{"field":"student_id"}}""")!.AsObject(),
        ["school-students"] = JsonNode.Parse("""{"fields":{"Medu":"dimension","age":"measure","name":"personal","student_id":"id"},"subject":{"field":"student_id"}}""")!.AsObject(),
        ["atm-errors"] = null,
    };

    private static Dictionary<string, string[]> Check(string json)
    {
        var errors = new Dictionary<string, string[]>();
        TileSpec spec = TileSpecs.Check(TileSpecs.Parse(JsonNode.Parse(json), "", errors)!, "", errors)!;
        Assert.Empty(errors);
        TileFields.Check(spec, Datasets, errors);
        return errors;
    }

    [Fact]
    public void Fields_of_the_workflow_pass()
    {
        Assert.Empty(Check("""{"kind":"measures","title":"t","workflow":"school-grades","measure":"grade","dimension":"studytime"}"""));
        Assert.Empty(Check("""{"kind":"measures","title":"t","workflow":"school-grades","measure":"grade","dimension":"Medu","dimensionWorkflow":"school-students"}"""));
        Assert.Empty(Check("""{"kind":"measures","title":"t","workflow":"school-grades","dimension":"student_id"}"""));
        Assert.Empty(Check("""{"kind":"measures","title":"t","workflow":"school-grades","dimension":"@source"}"""));
    }

    [Fact]
    public void A_dimension_of_another_workflow_points_to_dimensionWorkflow()
    {
        Dictionary<string, string[]> e = Check("""{"kind":"measures","title":"t","workflow":"school-grades","measure":"grade","dimension":"Medu"}""");
        Assert.Contains("dimensionWorkflow to school-students", e["dimension"][0]);
    }

    [Fact]
    public void A_measure_of_another_workflow_names_it()
    {
        Dictionary<string, string[]> e = Check("""{"kind":"measures","title":"t","workflow":"school-students","measure":"grade","dimension":"Medu"}""");
        Assert.Contains("It is a measure of school-grades", e["measure"][0]);
    }

    [Fact]
    public void Personal_and_unknown_fields_are_refused()
    {
        Assert.Contains("personal", Check("""{"kind":"measures","title":"t","workflow":"school-students","dimension":"name"}""")["dimension"][0]);
        Assert.Contains("none", Check("""{"kind":"measures","title":"t","workflow":"atm-errors","measure":"grade"}""")["measure"][0]);
    }

    [Fact]
    public void Other_kinds_are_not_checked() =>
        Assert.Empty(Check("""{"kind":"total","title":"t","workflow":"school-grades","range":"last_7d"}"""));

    [Fact]
    public void A_second_dimension_is_checked_in_its_own_workflow()
    {
        Assert.Empty(Check("""{"kind":"measures","title":"t","workflow":"school-grades","measure":"grade","dimension":"studytime","dimension2":"Medu","dimension2Workflow":"school-students"}"""));
        Dictionary<string, string[]> e = Check("""{"kind":"measures","title":"t","workflow":"school-grades","measure":"grade","dimension":"studytime","dimension2":"Medu"}""");
        Assert.Contains("dimension2Workflow to school-students", e["dimension2"][0]);
    }

    [Theory]
    [InlineData("""{"kind":"measures","title":"t","workflow":"g","measure":"grade","dimension2":"b"}""", "dimension")]
    [InlineData("""{"kind":"measures","title":"t","workflow":"g","dimension":"a","dimension2":"b"}""", "measure")]
    [InlineData("""{"kind":"measures","title":"t","workflow":"g","measure":"m","dimension":"a","dimension2":"a"}""", "dimension2")]
    [InlineData("""{"kind":"measures","title":"t","workflow":"g","measure":"m","dimension":"a","dimension2":"b","agg":"sum"}""", "agg")]
    [InlineData("""{"kind":"measures","title":"t","workflow":"g","measure":"m","dimension":"a","dimension2":"b","chart":"bar"}""", "chart")]
    [InlineData("""{"kind":"measures","title":"t","workflow":"g","measure":"m","dimension":"a","chart":"heatmap"}""", "chart")]
    [InlineData("""{"kind":"total","title":"t","range":"last_7d","dimension2":"b"}""", "dimension2")]
    public void A_two_factor_tile_needs_its_parts(string json, string field)
    {
        var errors = new Dictionary<string, string[]>();
        TileSpec? spec = TileSpecs.Parse(JsonNode.Parse(json), "", errors);
        TileSpecs.Check(spec!, "", errors);
        Assert.Contains(field, errors.Keys);
    }

    [Fact]
    public void A_two_factor_tile_is_a_heatmap_by_default()
    {
        var errors = new Dictionary<string, string[]>();
        TileSpec? spec = TileSpecs.Parse(JsonNode.Parse("""{"kind":"measures","title":"t","workflow":"g","measure":"m","dimension":"a","dimension2":"b","chart":"heatmap"}"""), "", errors);
        TileSpecs.Check(spec!, "", errors);
        Assert.Empty(errors);
    }

    [Theory]
    [InlineData("""{"kind":"measures","title":"t","workflow":"g","dimension":"a","top":10}""", "measure")]
    [InlineData("""{"kind":"measures","title":"t","workflow":"g","measure":"m","top":10}""", "dimension")]
    [InlineData("""{"kind":"measures","title":"t","workflow":"g","measure":"m","dimension":"a","top":0}""", "top")]
    [InlineData("""{"kind":"measures","title":"t","workflow":"g","measure":"m","dimension":"a","top":10,"agg":"avg"}""", "agg")]
    [InlineData("""{"kind":"measures","title":"t","workflow":"g","measure":"m","dimension":"a","top":10,"chart":"pie"}""", "chart")]
    [InlineData("""{"kind":"total","title":"t","range":"last_7d","top":10}""", "top")]
    public void A_top_tile_needs_its_parts(string json, string field)
    {
        var errors = new Dictionary<string, string[]>();
        TileSpecs.Check(TileSpecs.Parse(JsonNode.Parse(json), "", errors)!, "", errors);
        Assert.Contains(field, errors.Keys);
    }

    [Fact]
    public void A_top_tile_is_valid_with_a_measure_and_a_dimension()
    {
        Assert.Empty(Check("""{"kind":"measures","title":"t","workflow":"school-grades","measure":"grade","dimension":"Medu","dimensionWorkflow":"school-students","top":10}"""));
    }

    [Fact]
    public void Rich_dataset_fields_objects_are_recognized_for_tiles_and_personal_masking()
    {
        var richDataset = JsonNode.Parse("""
            {
              "fields": {
                "close": { "role": "measure", "unit": "USD", "format": "currency" },
                "symbol": { "role": "dimension", "label": "Symbol" },
                "email": { "role": "personal" }
              }
            }
            """)!.AsObject();
        var map = new Dictionary<string, JsonObject?> { ["crypto"] = richDataset };
        var errors = new Dictionary<string, string[]>();
        TileSpec spec = TileSpecs.Check(
            TileSpecs.Parse(JsonNode.Parse("""{"kind":"measures","title":"t","workflow":"crypto","measure":"close","dimension":"symbol"}"""), "", errors)!,
            "", errors)!;
        Assert.Empty(errors);
        TileFields.Check(spec, map, errors);
        Assert.Empty(errors);

        Assert.Equal(["email"], Fbmcp.Api.Core.Configs.Datasets.Personal(richDataset));

        var viewErrors = new List<string>();
        WorkflowViews.Check("crypto", JsonNode.Parse("""
            {
              "dataset": {
                "fields": {
                  "close": { "role": "measure", "unit": "USD" },
                  "symbol": { "role": "dimension" }
                },
                "views": [
                  { "kind": "measures", "title": "Close", "measure": "close", "dimension": "symbol" }
                ]
              }
            }
            """)!.AsObject(), viewErrors);
        Assert.Empty(viewErrors);
    }

    [Fact]
    public void Personal_fields_are_refused_in_seriesBy_filters_and_query_tiles()
    {
        Assert.Contains("personal", Check("""{"kind":"attribute","title":"t","workflow":"school-students","range":"today","attr":"age","seriesBy":"name"}""")["seriesBy"][0]);
        Assert.Contains("personal", Check("""{"kind":"measures","title":"t","workflow":"school-students","measure":"age","filters":[{"field":"name","op":"eq","value":"x"}]}""")["filters[0].field"][0]);
        Assert.Contains("personal", Check("""{"kind":"query","title":"t","workflow":"school-grades","filters":[{"field":"name","op":"isNull","workflow":"school-students"}]}""")["filters[0].field"][0]);
        Assert.Contains("personal", Check("""{"kind":"query","title":"t","workflow":"school-students","groupBy":["name"]}""")["groupBy[0]"][0]);
        Assert.Empty(Check("""{"kind":"query","title":"t","workflow":"school-students","measure":"age","agg":"sum","groupBy":["Medu"],"filters":[{"field":"Medu","op":"in","values":["1","2"]}]}"""));
    }
}
