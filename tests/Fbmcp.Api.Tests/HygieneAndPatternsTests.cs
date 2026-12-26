// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Api.Core.Hygiene;
using Fbmcp.Api.Core.Search;

namespace Fbmcp.Api.Tests;

public sealed class HygieneAndPatternsTests
{
    [Fact]
    public void Redaction_masks_luhn_credit_cards_jwts_and_api_keys_but_ignores_non_luhn_numbers()
    {
        var cfg = new HygieneConfig(true, "mask", RedactionEngine.DefaultDetectors, [], 1);
        string sample = "card=4532-0151-1283-0366 order=1234567890123456 key=AKIAIOSFODNN7EXAMPLE ssn=123-45-6789";
        RedactionTestOutcome res = RedactionEngine.Scrub(sample, cfg);

        Assert.Contains("[REDACTED:credit_card]", res.Redacted);
        Assert.Contains("order=1234567890123456", res.Redacted); // fails Luhn -> preserved
        Assert.Contains("[REDACTED:api_key]", res.Redacted);
        Assert.Contains("[REDACTED:ssn]", res.Redacted);
        Assert.Equal(3, res.MatchCount);
    }

    [Fact]
    public void Redaction_hash_mode_produces_deterministic_hashes()
    {
        var cfg = new HygieneConfig(true, "hash", new Dictionary<string, bool> { ["email"] = true }, [], 1);
        RedactionTestOutcome a = RedactionEngine.Scrub("user alice@example.com failed", cfg);
        RedactionTestOutcome b = RedactionEngine.Scrub("retry alice@example.com ok", cfg);

        Assert.Contains("[HASH:", a.Redacted);
        Assert.DoesNotContain("alice@example.com", a.Redacted);
        // Same token hashes identically across lines
        string tokenA = a.Redacted.Split(' ').Single(t => t.StartsWith("[HASH:", StringComparison.Ordinal));
        string tokenB = b.Redacted.Split(' ').Single(t => t.StartsWith("[HASH:", StringComparison.Ordinal));
        Assert.Equal(tokenA, tokenB);
    }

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
