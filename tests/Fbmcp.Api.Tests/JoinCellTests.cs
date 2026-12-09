// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Api.Core.Measures;

namespace Fbmcp.Api.Tests;

/// <summary>Two-factor groups of a join: the stats per pair of dimension values (docs/features/measures.md).</summary>
public class JoinCellTests
{
    [Fact]
    public void Cells_hold_the_stats_per_pair_and_groups_stay_as_they_were()
    {
        JoinColumn[] columns =
        [
            new("grade", "g", JoinKind.Mean, "grade"),
            new("study", "g", JoinKind.Dimension, "study"),
            new("medu", "s", JoinKind.Dimension, "Medu"),
        ];
        Dictionary<string, object>[] perColumn =
        [
            new() { ["a"] = 10.0, ["b"] = 14.0, ["c"] = 12.0, ["d"] = 6.0 },
            new() { ["a"] = "low", ["b"] = "low", ["c"] = "high", ["d"] = "high" },
            new() { ["a"] = "primary", ["b"] = "higher", ["c"] = "higher" },
        ];
        HashSet<string> all = ["a", "b", "c", "d"];

        (List<JoinGroup> groups, JoinGroup overall, List<JoinCell>? cells) = SubjectJoin.Groups(columns, perColumn, all, 1, 2);
        Assert.Equal(["high", "low"], groups.Select(g => g.Value));
        Assert.Equal(4, overall.Subjects);
        Assert.NotNull(cells);
        // Sorted by the first value, then the second; the subjects without a second value (d) come last in their row.
        Assert.Equal([("high", "higher"), ("high", null), ("low", "higher"), ("low", "primary")], cells.Select(c => (c.Value, c.Value2)));
        JoinCell lowHigher = cells.Single(c => c is { Value: "low", Value2: "higher" });
        Assert.Equal((1L, 14.0), (lowHigher.Subjects, lowHigher.Stats["grade"]!.Mean));
        Assert.Null(SubjectJoin.Groups(columns, perColumn, all, 1, -1).Cells);
    }

    [Fact]
    public void A_cohort_is_the_top_subjects_of_a_column_spread_over_a_dimension()
    {
        Dictionary<string, object>[] perColumn =
        [
            new() { ["a"] = 18.0, ["b"] = 17.0, ["c"] = 12.0, ["d"] = 6.0 },
            new() { ["a"] = "higher", ["b"] = "higher", ["c"] = "primary" },
        ];
        HashSet<string> all = ["a", "b", "c", "d", "e"]; // e has no grade
        JoinCohort top2 = SubjectJoin.Cohort(perColumn, all, 0, true, 1, 2);
        Assert.Equal(2, top2.Subjects);
        Assert.Equal([("higher", 2L)], top2.Groups.Select(g => (g.Value, g.Subjects)));
        // Highest three: the third has a primary-educated mother; ascending takes the lowest, d has no value.
        Assert.Equal([("higher", 2L), ("primary", 1L)], SubjectJoin.Cohort(perColumn, all, 0, true, 1, 3).Groups.Select(g => (g.Value, g.Subjects)));
        JoinCohort bottom = SubjectJoin.Cohort(perColumn, all, 0, false, 1, 2);
        Assert.Equal([(null, 1L), ("primary", 1L)], bottom.Groups.Select(g => (g.Value, g.Subjects)).OrderBy(x => x.Item1 is null ? 1 : 0).Reverse());
    }
}
