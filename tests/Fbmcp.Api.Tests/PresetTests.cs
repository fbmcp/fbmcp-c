// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using Fbmcp.Api.Core.Configs;

namespace Fbmcp.Api.Tests;

/// <summary>A workflow's domain: same answers as daph's inferPreset (src/app/workspaces/shared/workspace-resolver.ts).</summary>
public class PresetTests
{
    private static JsonObject Set(string json) => (JsonObject)JsonNode.Parse(json)!;

    [Fact]
    public void Plain_events_are_monitoring() => Assert.Equal("monitoring", Presets.Of(null, "always-on-errors"));

    [Fact]
    public void The_named_preset_wins_over_the_fields() =>
        Assert.Equal("schools", Presets.Of(Set("""{"dashboard":{"preset":"schools"},"fields":{"open":{},"high":{},"low":{},"close":{}}}"""), "w"));

    [Fact]
    public void An_unknown_named_preset_falls_back_to_the_fields() =>
        Assert.Equal("financial", Presets.Of(Set("""{"dashboard":{"preset":"crypto"},"fields":{"Open":{},"High":{},"Low":{},"Close":{}}}"""), "w"));

    [Theory]
    [InlineData("""{"fields":{"price":{},"postcode":{}}}""", "w", "real-estate")]
    [InlineData("""{"fields":{}}""", "uk-ppd-2024", "real-estate")]
    [InlineData("""{"fields":{"revpar":{}}}""", "w", "hotels")]
    [InlineData("""{"fields":{}}""", "group-pnl", "hotels")]
    [InlineData("""{"fields":{},"subject":{"field":"student_id"}}""", "w", "schools")]
    [InlineData("""{"fields":{},"shape":"measurements"}""", "w", "schools")]
    [InlineData("""{"fields":{},"shape":"events"}""", "w", "monitoring")]
    public void The_fields_decide_when_no_preset_is_named(string dataset, string id, string expected) =>
        Assert.Equal(expected, Presets.Of(Set(dataset), id));

    [Fact]
    public void Known_presets_are_the_five_domains()
    {
        Assert.Equal(["monitoring", "schools", "hotels", "financial", "real-estate"], Presets.All);
        Assert.False(Presets.IsKnown("general"));
    }
}
