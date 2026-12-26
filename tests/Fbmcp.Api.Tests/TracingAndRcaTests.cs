// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Api.Core.Topology;
using Fbmcp.Api.Core.Traces;
using Fbmcp.Api.Data;

namespace Fbmcp.Api.Tests;

public sealed class TracingAndRcaTests
{
    [Fact]
    public void CriticalPath_follows_slowest_child_chain()
    {
        DateTimeOffset t0 = new(2026, 12, 26, 10, 0, 0, TimeSpan.Zero);
        TraceSpan[] spans =
        [
            new() { SpanId = "root", TraceId = "t1", Service = "api", Operation = "POST /pay", StartedAt = t0, DurationMs = 500 },
            new() { SpanId = "fast", TraceId = "t1", ParentSpanId = "root", Service = "cache", Operation = "GET", StartedAt = t0, DurationMs = 15 },
            new() { SpanId = "slow", TraceId = "t1", ParentSpanId = "root", Service = "payments", Operation = "charge", StartedAt = t0, DurationMs = 420 },
            new() { SpanId = "db", TraceId = "t1", ParentSpanId = "slow", Service = "postgres", Operation = "INSERT", StartedAt = t0, DurationMs = 390 },
        ];

        IReadOnlyList<string> path = TraceService.ComputeCriticalPath(spans);
        Assert.Equal(["root", "slow", "db"], path);
    }

    [Fact]
    public void CausalRca_identifies_deepest_upstream_root_cause_and_blast_radius()
    {
        TopologyNodeRecord[] nodes =
        [
            new("terminal-04", "terminal", "warning", 1, 0.08, 450, 120),
            new("payment-api", "service", "critical", 1, 0.14, 920, 400),
            new("core-db", "database", "critical", 2, 0.25, 1800, 600),
        ];
        TopologyEdge[] edges =
        [
            new() { Id = "E1", Workspace = "ops", SourceNode = "terminal-04", TargetNode = "payment-api", Relation = "calls" },
            new() { Id = "E2", Workspace = "ops", SourceNode = "payment-api", TargetNode = "core-db", Relation = "calls" },
        ];
        ChangeEvent[] changes =
        [
            new() { Id = "C1", Workspace = "ops", Kind = "deploy", Title = "core-db index migration", Entity = "core-db" },
        ];

        RootCauseAnalysisRecord rca = CausalRcaEngine.Analyze("ops", nodes, edges, [], changes);
        Assert.NotNull(rca.PrimarySuspect);
        Assert.Equal("core-db", rca.PrimarySuspect!.Node);
        Assert.Contains("payment-api", rca.Symptoms);
        Assert.Contains("terminal-04", rca.Symptoms);
        Assert.Equal(["payment-api", "terminal-04"], rca.BlastRadius);
        Assert.Contains("recent change/deploy", rca.PrimarySuspect.Reason);
    }
}
