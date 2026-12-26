// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Api.Core.Alerts;
using Fbmcp.Api.Core.Dashboards;
using Fbmcp.Api.Core.ReportDocuments;
using Fbmcp.Api.Core.Search;
using Fbmcp.Api.Core.Settings;
using Fbmcp.Api.Data;

namespace Fbmcp.Api.Tests;

public sealed class HeadlessMonitoringTests
{
    [Fact]
    public void Workspace_status_evaluates_verdict_attention_and_entity_states()
    {
        DateTimeOffset now = new(2026, 12, 26, 18, 0, 0, TimeSpan.Zero);
        List<OverviewDay> days = [.. Enumerable.Range(1, 14).Select(d => new OverviewDay(new DateOnly(2026, 12, d), 1000))];
        var wf = new OverviewWorkflow(
            "pos-errors",
            null,
            days,
            now,
            5200,
            [new OverviewTerminal("term-01", 4500), new OverviewTerminal("term-quiet", 5)],
            [new OverviewTerminal("term-01", 14 * 200), new OverviewTerminal("term-quiet", 14 * 300)],
            [],
            null);

        var firingAlert = new AlertInstance
        {
            Id = "01J00000000000000000000010",
            Workspace = "payments",
            WorkflowId = "pos-errors",
            Kind = AlertKinds.EventsSpike,
            Title = "pos-errors spike",
            Summary = "5.2x usual",
            Severity = AlertSeverities.Critical,
            State = AlertStates.Firing,
        };

        MonitoringWorkspaceStatus status = MonitoringStatusService.BuildWorkspaceStatus(
            "payments", now, 14, DetectionSettingsService.Defaults, [wf], [firingAlert]);

        Assert.Equal("payments", status.Workspace);
        Assert.Equal("bad", status.Verdict.Tone);
        Assert.Equal(5200, status.Kpis.Last24h);
        Assert.Equal(1000, status.Kpis.UsualDay);
        Assert.Equal(1, status.Kpis.FiringCritical);
        Assert.Equal(1, status.Kpis.EntitiesCritical);
        Assert.Equal(1, status.Kpis.EntitiesQuiet);
        Assert.Contains(status.Entities, e => e.Entity == "term-01" && e.State == "critical");
        Assert.Contains(status.Entities, e => e.Entity == "term-quiet" && e.State == "quiet");
    }

    [Fact]
    public void Report_exporter_renders_markdown_and_html_without_browser()
    {
        var doc = new ReportDocumentModel(
            Id: Guid.NewGuid(),
            Title: "Weekly Operations <Ops>",
            Preset: "monitoring",
            Range: "7d",
            From: new DateTimeOffset(2026, 12, 19, 0, 0, 0, TimeSpan.Zero),
            To: new DateTimeOffset(2026, 12, 26, 0, 0, 0, TimeSpan.Zero),
            Blocks:
            [
                new ReportBlock { Id = "h1", Type = "heading", Level = 1, Text = "Executive Summary" },
                new ReportBlock { Id = "t1", Type = "text", Text = "All terminals stable." },
                new ReportBlock { Id = "k1", Type = "kpis", Title = "Headline KPIs", Kpis = [new ReportKpi("Events", "12,400", "+4%")] },
                new ReportBlock { Id = "tb1", Type = "table", Title = "Top Sources", Columns = ["Terminal", "Count"], Rows = [["term-01", "500"]] },
            ],
            Status: ReportStatus.Final,
            FinalizedAt: new DateTimeOffset(2026, 12, 26, 0, 0, 0, TimeSpan.Zero),
            Visibility: DashboardVisibility.Everyone,
            OwnerId: "auto",
            OwnerName: "Automatic",
            Version: 1,
            CreatedAt: DateTimeOffset.UtcNow,
            UpdatedAt: DateTimeOffset.UtcNow,
            Automatic: new AutomaticReport("payments", "weekly", DateTimeOffset.UtcNow, false, false, "none", null));

        string md = ReportDocumentExporter.ToMarkdown(doc);
        Assert.Contains("# Weekly Operations <Ops>", md, StringComparison.Ordinal);
        Assert.Contains("## Executive Summary", md, StringComparison.Ordinal);
        Assert.Contains("| Events | 12,400 | +4% |", md, StringComparison.Ordinal);
        Assert.Contains("| term-01 | 500 |", md, StringComparison.Ordinal);

        string html = ReportDocumentExporter.ToHtml(doc);
        Assert.Contains("<h1>Weekly Operations &lt;Ops&gt;</h1>", html, StringComparison.Ordinal);
        Assert.Contains("<td>12,400</td>", html, StringComparison.Ordinal);
    }

    [Fact]
    public void Prometheus_metrics_and_otlp_parser_work_for_headless_interop()
    {
        DateTimeOffset now = new(2026, 12, 26, 18, 0, 0, TimeSpan.Zero);
        var ws = new MonitoringWorkspaceStatus(
            "payments",
            now,
            new MonitoringVerdictModel("ok", "Normal", "Summary"),
            new MonitoringKpisModel(1200, 1000, 20, 2, 1, 2, 0, 10, 1, 1, 0),
            [],
            []);

        string prom = MonitoringStatusService.FormatPrometheus([ws], 3, 1);
        Assert.Contains("fbmcp_monitoring_events_24h{workspace=\"payments\"} 1200", prom, StringComparison.Ordinal);
        Assert.Contains("fbmcp_monitoring_alerts_firing{workspace=\"payments\",severity=\"critical\"} 1", prom, StringComparison.Ordinal);
        Assert.Contains("fbmcp_agents_total{state=\"online\"} 3", prom, StringComparison.Ordinal);

        var otlp = System.Text.Json.Nodes.JsonNode.Parse("""
        {
          "resourceSpans": [{
            "resource": {
              "attributes": [
                { "key": "service.name", "value": { "stringValue": "checkout-api" } },
                { "key": "fbmcp.workspace", "value": { "stringValue": "payments" } }
              ]
            },
            "scopeSpans": [{
              "spans": [{
                "traceId": "4bf92f3577b34da6a3ce929d0e0e4736",
                "spanId": "00f067aa0ba902b7",
                "name": "POST /charge",
                "kind": 2,
                "startTimeUnixNano": "1766772000000000000",
                "endTimeUnixNano": "1766772000250000000",
                "status": { "code": 2, "message": "timeout" }
              }]
            }]
          }]
        }
        """)!.AsObject();

        var parsed = Fbmcp.Api.Core.Traces.OtlpTraceParser.ParseResourceSpans(otlp, "monitoring");
        Assert.True(parsed.ContainsKey("payments"));
        var span = Assert.Single(parsed["payments"]);
        Assert.Equal("checkout-api", span.Service);
        Assert.Equal("POST /charge", span.Operation);
        Assert.Equal("server", span.Kind);
        Assert.Equal("error", span.Status);
        Assert.Equal(250, span.DurationMs);
    }
}
