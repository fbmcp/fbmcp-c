// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using Fbmcp.Api.Core.Reports;
using Fbmcp.Api.Core.Settings;
using Xunit;

namespace Fbmcp.Api.Tests;

public class DetectionSettingsTests
{
    private static Dictionary<string, string[]> Errors(string json, out Dictionary<string, double> values)
    {
        var errors = new Dictionary<string, string[]>();
        values = DetectionSettingsService.Check(JsonNode.Parse(json) as JsonObject, errors);
        return errors;
    }

    [Fact]
    public void Accepts_values_in_range()
    {
        Assert.Empty(Errors("""{"eventsRatio":3,"baselineDays":7,"quietShare":0.2}""", out Dictionary<string, double> v));
        Assert.Equal(3, v["eventsRatio"]);
        Assert.Equal(7, v["baselineDays"]);
    }

    [Theory]
    [InlineData("""{"eventsRatio":0.5}""")]
    [InlineData("""{"failMin":-1}""")]
    [InlineData("""{"terminalShare":1.5}""")]
    [InlineData("""{"baselineDays":2.5}""")]
    [InlineData("""{"baselineDays":0}""")]
    [InlineData("""{"runSilenceMinutes":"ten"}""")]
    [InlineData("""{"nonsense":1}""")]
    public void Refuses_values_out_of_range(string json) => Assert.Single(Errors(json, out _));

    [Fact]
    public void Defaults_match_the_report_thresholds()
    {
        ReportThresholds t = ReportThresholds.From(DetectionSettingsService.Defaults);
        Assert.Equal(ReportThresholds.Defaults, t);
    }

    [Fact]
    public void A_workflow_wins_over_the_portal_settings()
    {
        ReportThresholds portal = ReportThresholds.Defaults with { EventsRatio = 5, FailMin = 7 };
        ReportThresholds t = ReportThresholds.Parse("""{"eventsRatio":3}""", portal);
        Assert.Equal(3, t.EventsRatio);
        Assert.Equal(7, t.FailMin);
    }
}
