// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using Fbmcp.Api.Core.Measures;
using Fbmcp.Api.Data;

namespace Fbmcp.Api.Tests;

/// <summary>fbmcp-c's copy of fbmcp-w's value sketch (docs/features/measures.md): the same JSON as fbmcp-w's MeasureTests.</summary>
public class MeasureSketchTests
{
    /// <summary>1..65, 0, -1 and -100 in buckets; the same bytes as fbmcp-w's MeasureTests.BucketedJson.</summary>
    private const string BucketedJson =
        """{"b":[0,35,55,70,81,90,98,105,110,116,121,125,129,133,136,140,143,145,148,151,153,156,158,160,162,164,166,168,170,171,173,175,176,178,179,180,182,183,185,186,187,188,189,191,192,193,194,195,196,197,198,199,200,201,202,203,204,205,206,207,208,209,210],"n":[1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,2,1,1,1,1,2],"nb":[0,232],"nn":[1,1],"z":1}""";

    private static MeasureSketch Of(params double[] values)
    {
        var s = new MeasureSketch();
        foreach (double v in values) s.Add(v);
        return s;
    }

    private static double[] Range(int from, int count) => [.. Enumerable.Range(from, count).Select(i => (double)i)];

    [Fact]
    public void The_json_is_the_same_as_fbmcp_w()
    {
        Assert.Equal("""{"v":[-2,0,1.5,3],"n":[1,2,1,2]}""", Of(3, 1.5, 3, -2, 0, -0.0).ToJson());
        Assert.Equal(BucketedJson, Of([.. Range(1, 65), 0, -1, -100]).ToJson());
    }

    [Fact]
    public void Both_forms_read_back_unchanged()
    {
        Assert.Equal(BucketedJson, MeasureSketch.Parse(BucketedJson)!.ToJson());
        Assert.Equal(68, MeasureSketch.Parse(BucketedJson)!.Count);
        Assert.Equal("""{"v":[6,8],"n":[1,1]}""", MeasureSketch.Parse("""{"v":[8,6],"n":[1,1]}""")!.ToJson());
        Assert.Null(MeasureSketch.Parse("""{"v":[1,2],"n":[1]}"""));
        Assert.Null(MeasureSketch.Parse("""{"b":[1],"n":[-1]}"""));
        Assert.Null(MeasureSketch.Parse("""[1,2]"""));
    }

    [Fact]
    public void Merges_give_the_same_sketch_in_any_order()
    {
        MeasureSketch a = Of(1, 2, 2);
        a.Merge(Of(2, 3));
        Assert.Equal("""{"v":[1,2,3],"n":[1,3,1]}""", a.ToJson());

        MeasureSketch c = Of(Range(0, 40));
        c.Merge(Of(Range(40, 40)));
        Assert.Equal(Of(Range(0, 80)).ToJson(), c.ToJson());

        MeasureSketch left = Of(5, -5);
        left.Merge(MeasureSketch.Parse(Of(Range(1, 100)).ToJson())!);
        MeasureSketch right = Of(Range(1, 100));
        right.Merge(Of(5, -5));
        Assert.Equal(left.ToJson(), right.ToJson());
        Assert.Equal(Of([.. Range(1, 100), 5, -5]).ToJson(), left.ToJson());
    }

    [Fact]
    public void A_measure_row_needs_a_matching_sketch()
    {
        RunMeasure m = MeasureInput.Read(JsonNode.Parse("""
            {"day":"2026-12-01","dimension":"subject","value":"Math","measure":"grade","n":2,"invalid":1,"sum":14,"min":6,"max":8,"sketch":{"v":[6,8],"n":[1,1]}}
            """)!.AsObject())!;
        Assert.Equal((2L, 1L, 14.0, 6.0, 8.0), (m.N, m.Invalid, m.Sum, m.Min!.Value, m.Max!.Value));
        Assert.Null(MeasureInput.Read(JsonNode.Parse("""{"dimension":"s","value":"x","measure":"g","n":3,"sketch":{"v":[6],"n":[1]}}""")!.AsObject()));
        Assert.Null(MeasureInput.Read(JsonNode.Parse("""{"dimension":"","value":"x","measure":"","n":3}""")!.AsObject()));
        Assert.Equal("", MeasureInput.Read(JsonNode.Parse("""{"day":"bad","dimension":"","value":"","measure":"","n":3}""")!.AsObject())!.Day);

        RunMeasure more = MeasureInput.Read(JsonNode.Parse("""
            {"dimension":"subject","value":"Math","measure":"grade","n":1,"sum":10,"min":10,"max":10,"sketch":{"v":[10],"n":[1]}}
            """)!.AsObject())!;
        MeasureInput.Merge(m, more);
        Assert.Equal((3L, 24.0, 6.0, 10.0), (m.N, m.Sum, m.Min!.Value, m.Max!.Value));
        Assert.Equal("""{"v":[6,8,10],"n":[1,1,1]}""", m.Sketch);
    }
}
