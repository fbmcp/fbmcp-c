// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Api.Core.Measures;
using Fbmcp.Api.Core.SavedFilters;

namespace Fbmcp.Api.Tests;

public class SavedFilterTests
{
    private static (List<SavedFilter> Filters, Dictionary<string, string[]> Errors) Run(params SavedFilter?[] filters)
    {
        var errors = new Dictionary<string, string[]>();
        return (SavedFilterService.Check(filters, errors), errors);
    }

    private static SavedFilter F(string name, string? range = null, string? from = null, string? to = null, params SavedFilterCondition[] where) =>
        new(name, range, from, to, ["school-grades"], null, where);

    [Fact]
    public void A_filter_is_trimmed_and_its_empty_values_dropped()
    {
        (List<SavedFilter> filters, Dictionary<string, string[]> errors) =
            Run(F("  Term 1 ", "30d", null, null, new SavedFilterCondition(" school ", [" A ", "", "A"], null, null)));
        Assert.Empty(errors);
        SavedFilter f = Assert.Single(filters);
        Assert.Equal("Term 1", f.Name);
        SavedFilterCondition c = Assert.Single(f.Where!);
        Assert.Equal("school", c.Field);
        Assert.Equal(["A"], c.Values);
    }

    [Fact]
    public void Names_are_1_to_40_characters_and_unique_ignoring_case()
    {
        Assert.Equal(["1-40 characters"], Run(F(" ")).Errors["filters[0].name"]);
        Assert.Equal(["used by another filter"], Run(F("A"), F("a")).Errors["filters[1].name"]);
    }

    [Fact]
    public void Time_is_a_preset_or_two_days_not_both()
    {
        Assert.Empty(Run(F("a", from: "2026-01-01", to: "2026-02-01")).Errors);
        Assert.Contains("filters[0].range", Run(F("a", "30d", "2026-01-01", "2026-02-01")).Errors.Keys);
        Assert.Contains("filters[0].from", Run(F("a", from: "2026-01-01")).Errors.Keys);
        Assert.Contains("filters[0].from", Run(F("a", from: "2026-02-01", to: "2026-01-01")).Errors.Keys);
    }

    [Fact]
    public void A_condition_needs_a_field_and_values_or_a_range()
    {
        Assert.Contains("filters[0].where[0]", Run(F("a", where: new SavedFilterCondition("age", null, null, null))).Errors.Keys);
        Assert.Contains("filters[0].where[0].max", Run(F("a", where: new SavedFilterCondition("age", null, 16, 10))).Errors.Keys);
        Assert.Contains("filters[0].where[0].field", Run(F("a", where: new SavedFilterCondition("", ["x"], null, null))).Errors.Keys);
        Assert.Empty(Run(F("a", where: new SavedFilterCondition("age", null, 10, 16))).Errors);
    }

    [Fact]
    public void A_join_cohort_keeps_the_subjects_that_pass_every_condition()
    {
        JoinColumn[] columns =
        [
            new("grade", "g", JoinKind.Mean, "grade"),
            new("school", "s", JoinKind.Dimension, "school"),
            new("age", "s", JoinKind.Dimension, "age"),
        ];
        Dictionary<string, object>[] perColumn =
        [
            new() { ["a"] = 10.0, ["b"] = 14.0, ["c"] = 12.0, ["d"] = 6.0 },
            new() { ["a"] = "A", ["b"] = "a", ["c"] = "B", ["d"] = "A" },
            new() { ["a"] = "11", ["b"] = "15", ["c"] = "11", ["d"] = SubjectJoin.NoValue },
        ];
        HashSet<string> all = ["a", "b", "c", "d", "e"];

        Assert.Equal(["a", "b", "d"], SubjectJoin.Keep(columns, perColumn, all, [new("school", ["A"], null, null)]).Order());
        // Age is a text of digits: a range reads it as a number; d has no age and e is in no column, so neither passes.
        Assert.Equal(["a"], SubjectJoin.Keep(columns, perColumn, all, [new("school", ["A"], null, null), new("age", null, 10, 12)]).Order());
        Assert.Equal(["b"], SubjectJoin.Keep(columns, perColumn, all, [new("grade", null, 13, null)]).Order());
    }
}
