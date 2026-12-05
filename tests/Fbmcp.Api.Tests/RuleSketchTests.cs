// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using Fbmcp.Api.Core.Rules;

namespace Fbmcp.Api.Tests;

/// <summary>The duration sketch must give fbmcp-w's buckets and percentiles (docs/features/rules.md).</summary>
public class RuleSketchTests
{
    [Theory]
    [InlineData(0, -1)]
    [InlineData(1, 0)]
    [InlineData(2, 35)]
    [InlineData(3, 55)]
    [InlineData(10, 116)]
    [InlineData(59, 205)]
    [InlineData(60, 206)]
    [InlineData(61, 207)]
    [InlineData(100, 232)]
    [InlineData(1000, 348)]
    [InlineData(5000, 430)]
    [InlineData(60000, 555)]
    [InlineData(3600000, 762)]
    [InlineData(86400000, 922)]
    public void Buckets_match_the_golden_vectors(long ms, int bucket) => Assert.Equal(bucket, RuleSketch.Bucket(ms));

    [Fact]
    public void Percentiles_of_merged_sketches_are_within_one_percent()
    {
        var a = new RuleSketch();
        var b = new RuleSketch();
        for (long ms = 1; ms <= 500; ms++) a.Add(ms * 10);
        for (long ms = 501; ms <= 1000; ms++) b.Add(ms * 10);
        a.Merge(RuleSketch.ParseText(b.ToJson())!);
        Assert.Equal(1000, a.Count);
        foreach ((double q, long exact) in new[] { (0.5, 5000L), (0.95, 9500L), (0.99, 9900L) })
        {
            long p = a.Percentile(q, 10, 10000)!.Value;
            Assert.InRange(p, exact * 0.99, exact * 1.01);
        }
        Assert.Equal(0, new RuleSketch { }.Percentile(0.5, 0, 0) ?? 0);
    }

    [Fact]
    public void Invalid_sketches_are_refused()
    {
        Assert.Null(RuleSketch.ParseText("""{"b":[1,2],"n":[1]}"""));
        Assert.Null(RuleSketch.ParseText("""{"b":[-2],"n":[1]}"""));
        Assert.Null(RuleSketch.ParseText("""{"b":[3],"n":[-1]}"""));
        Assert.Null(RuleSketch.ParseText("not json"));
        Assert.Equal(3, RuleSketch.Parse(JsonNode.Parse("""{"b":[-1,430],"n":[1,2]}"""))!.Count);
    }

    [Fact]
    public void A_rules_section_is_read_with_its_defaults()
    {
        var rules = RuleQueries.FromConfig("wf", """
            { "rules": { "entries": [
              { "name": "a", "steps": [ { "filter": {} }, { "filter": {} } ] },
              { "name": "Not Valid", "steps": [] },
              { "name": "b", "kind": "duration", "steps": [ { "name": "go", "filter": {} }, { "filter": {}, "mode": "forbidden" } ] } ] } }
            """).ToList();
        Assert.Equal(["a:sequence:step1/required,step2/required", "b:duration:go/required,step2/forbidden"],
            rules.Select(r => $"{r.Name}:{r.Kind}:{string.Join(",", r.Steps.Select(s => s.Name + "/" + s.Mode))}"));
        Assert.Empty(RuleQueries.FromConfig("wf", "{}"));
        Assert.Empty(RuleQueries.FromConfig("wf", "not json"));
    }

    [Fact]
    public void Durations_without_a_timed_instance_have_no_statistics()
    {
        Assert.Same(RuleDurations.None, RuleQueries.Durations(0, 0, null, null, null));
        RuleDurations d = RuleQueries.Durations(2, 30, 10, 20, """[{"b":[116],"n":[1]},{"b":[151],"n":[1]}]""");
        Assert.Equal((2L, 10L, 15.0, 20L, 10L, 20L), (d.Count, d.Min!.Value, d.Avg!.Value, d.Max!.Value, d.P50!.Value, d.P99!.Value));
    }
}
