// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Api.Core.Search;

namespace Fbmcp.Api.Tests;

public sealed class LogPatternsTests
{
    [Fact]
    public void DrainClusterer_groups_similar_lines_and_flags_new_templates()
    {
        DateTimeOffset t0 = new(2026, 12, 26, 10, 0, 0, TimeSpan.Zero);
        PatternInputLine[] lines =
        [
            new(t0, "Timeout connecting to 10.0.1.4 after 5012ms", "term-01"),
            new(t0.AddMinutes(5), "Timeout connecting to 10.0.1.9 after 3020ms", "term-02"),
            new(t0.AddMinutes(10), "Firmware fault 9f2a1c00-1111-2222-3333-444455556666", "term-01"),
        ];
        PatternInputLine[] baseline =
        [
            new(t0.AddDays(-1), "Timeout connecting to 10.0.1.4 after 1000ms", "term-01"),
        ];

        LogPatternResult res = DrainClusterer.Cluster(lines, baseline);
        Assert.Equal(3, res.TotalLines);
        Assert.Equal(2, res.Clusters.Count);
        Assert.Equal(2, res.Clusters[0].Count);
        Assert.False(res.Clusters[0].IsNew);
        Assert.True(res.Clusters[1].IsNew);
        Assert.Contains("<UUID>", res.Clusters[1].Template);
    }
}
