// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.Core.Topology;

internal sealed record TopologyNodeRecord(
    string Id,
    string Kind,
    string Health,
    int FiringAlerts,
    double ErrorRate,
    double P95Ms,
    long CallCount);

internal sealed record TopologyGraphRecord(
    string Workspace,
    IReadOnlyList<TopologyNodeRecord> Nodes,
    IReadOnlyList<TopologyEdge> Edges);

internal sealed record RcaSuspectRecord(
    string Node,
    string Kind,
    double Confidence,
    string Reason,
    int FiringAlerts,
    double ErrorRate,
    int UpstreamDepth);

internal sealed record RootCauseAnalysisRecord(
    string Workspace,
    RcaSuspectRecord? PrimarySuspect,
    string Summary,
    IReadOnlyList<RcaSuspectRecord> RootCauses,
    IReadOnlyList<string> Symptoms,
    IReadOnlyList<string> BlastRadius,
    IReadOnlyList<ChangeEvent> RecentChanges,
    IReadOnlyList<AlertInstance> FiringAlerts);

/// <summary>Pure graph-based causal root-cause analyzer correlating topology, alerts, RED errors, and deployments.</summary>
internal static class CausalRcaEngine
{
    public static RootCauseAnalysisRecord Analyze(
        string workspace,
        IReadOnlyList<TopologyNodeRecord> nodes,
        IReadOnlyList<TopologyEdge> edges,
        IReadOnlyList<AlertInstance> firingAlerts,
        IReadOnlyList<ChangeEvent> recentChanges,
        string? focusNode = null)
    {
        Dictionary<string, TopologyNodeRecord> nodeMap = nodes.ToDictionary(n => n.Id, StringComparer.OrdinalIgnoreCase);

        // Edge semantics: SourceNode calls/depends_on TargetNode -> TargetNode is upstream dependency of SourceNode.
        ILookup<string, string> dependenciesOf = edges.ToLookup(e => e.SourceNode, e => e.TargetNode, StringComparer.OrdinalIgnoreCase);
        ILookup<string, string> dependentsOf = edges.ToLookup(e => e.TargetNode, e => e.SourceNode, StringComparer.OrdinalIgnoreCase);

        HashSet<string> unhealthy = new(StringComparer.OrdinalIgnoreCase);
        foreach (TopologyNodeRecord n in nodes)
        {
            if (n.Health != "healthy") unhealthy.Add(n.Id);
        }
        foreach (AlertInstance a in firingAlerts)
        {
            if (!string.IsNullOrWhiteSpace(a.Entity)) unhealthy.Add(a.Entity);
        }

        if (unhealthy.Count == 0)
        {
            return new RootCauseAnalysisRecord(
                workspace, null,
                "All observed services and entities are currently healthy with no firing alerts.",
                [], [], [], recentChanges, firingAlerts);
        }

        // Candidates: if focusNode given, start from focusNode and walk its dependencies; otherwise all unhealthy nodes.
        HashSet<string> scope = new(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(focusNode))
        {
            CollectReachable(focusNode, dependenciesOf, scope);
            scope.IntersectWith(unhealthy);
            if (scope.Count == 0) scope.Add(focusNode);
        }
        else
        {
            foreach (string u in unhealthy) scope.Add(u);
        }

        // An unhealthy node is a root-cause suspect if none of its direct dependencies are also unhealthy.
        var rootCandidates = new List<RcaSuspectRecord>();
        var symptoms = new List<string>();
        foreach (string id in scope)
        {
            bool hasUnhealthyDep = dependenciesOf[id].Any(dep => unhealthy.Contains(dep));
            if (hasUnhealthyDep)
            {
                symptoms.Add(id);
                continue;
            }
            nodeMap.TryGetValue(id, out TopologyNodeRecord? node);
            int alertCount = node?.FiringAlerts ?? firingAlerts.Count(a => string.Equals(a.Entity, id, StringComparison.OrdinalIgnoreCase));
            double errRate = node?.ErrorRate ?? 0;
            bool hasChange = recentChanges.Any(c =>
                string.Equals(c.Entity, id, StringComparison.OrdinalIgnoreCase)
                || c.Title.Contains(id, StringComparison.OrdinalIgnoreCase));

            var blast = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            CollectReachable(id, dependentsOf, blast);
            blast.Remove(id);

            double score = 0.45
                + Math.Min(0.25, alertCount * 0.12)
                + Math.Min(0.15, errRate * 0.5)
                + (hasChange ? 0.12 : 0)
                + Math.Min(0.08, blast.Count * 0.03);
            double confidence = Math.Round(Math.Clamp(score, 0.1, 0.99), 2);

            var reasons = new List<string>();
            if (alertCount > 0) reasons.Add($"{alertCount} firing alert{(alertCount == 1 ? "" : "s")}");
            if (errRate >= 0.05) reasons.Add($"{errRate * 100:0.#}% trace error rate");
            if (hasChange) reasons.Add("recent change/deploy detected");
            if (blast.Count > 0) reasons.Add($"impacts {blast.Count} downstream dependent{(blast.Count == 1 ? "" : "s")}");
            if (reasons.Count == 0) reasons.Add("deepest unhealthy dependency in graph");

            rootCandidates.Add(new RcaSuspectRecord(
                id, node?.Kind ?? "service", confidence, string.Join(" · ", reasons), alertCount, errRate, blast.Count));
        }

        List<RcaSuspectRecord> ranked = [.. rootCandidates.OrderByDescending(r => r.Confidence).ThenByDescending(r => r.UpstreamDepth)];
        RcaSuspectRecord? primary = ranked.Count > 0 ? ranked[0] : null;

        var blastRadius = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (primary is not null)
        {
            CollectReachable(primary.Node, dependentsOf, blastRadius);
            blastRadius.Remove(primary.Node);
        }

        string summary = primary is null
            ? $"{unhealthy.Count} unhealthy nodes detected with cyclic dependencies."
            : $"{primary.Node} is the primary root-cause suspect ({primary.Confidence * 100:0}% confidence: {primary.Reason})"
              + (blastRadius.Count > 0 ? $", affecting {string.Join(", ", blastRadius.Take(5))}." : ".");

        return new RootCauseAnalysisRecord(
            workspace, primary, summary, ranked,
            [.. symptoms.Order(StringComparer.OrdinalIgnoreCase)],
            [.. blastRadius.Order(StringComparer.OrdinalIgnoreCase)],
            recentChanges, firingAlerts);
    }

    private static void CollectReachable(string start, ILookup<string, string> adj, HashSet<string> visited)
    {
        var stack = new Stack<string>();
        stack.Push(start);
        while (stack.Count > 0)
        {
            string cur = stack.Pop();
            if (!visited.Add(cur)) continue;
            foreach (string next in adj[cur])
            {
                if (!visited.Contains(next)) stack.Push(next);
            }
        }
    }
}

/// <summary>Loads topology graphs enriched with live alerts and RED metrics, and runs CausalRcaEngine.</summary>
internal sealed class TopologyService(FbmcpDbContext db, TimeProvider time)
{
    public async Task<TopologyGraphRecord> GetGraphAsync(string workspace, CancellationToken ct)
    {
        List<TopologyEdge> edges = await db.TopologyEdges.AsNoTracking()
            .Where(e => e.Workspace == workspace).OrderBy(e => e.SourceNode).ThenBy(e => e.TargetNode).ToListAsync(ct);

        List<AlertInstance> firing = await db.AlertInstances.AsNoTracking()
            .Where(a => a.Workspace == workspace && a.State == AlertStates.Firing).ToListAsync(ct);

        DateTimeOffset recentCutoff = time.GetUtcNow().AddHours(-2);
        List<TraceSpan> recentSpans = await db.TraceSpans.AsNoTracking()
            .Where(s => s.Workspace == workspace && s.StartedAt >= recentCutoff).Take(5000).ToListAsync(ct);

        var nodeKinds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (TopologyEdge e in edges)
        {
            nodeKinds.TryAdd(e.SourceNode, e.SourceKind);
            nodeKinds.TryAdd(e.TargetNode, e.TargetKind);
        }
        foreach (TraceSpan s in recentSpans)
        {
            nodeKinds.TryAdd(s.Service, "service");
        }
        foreach (AlertInstance a in firing)
        {
            if (!string.IsNullOrWhiteSpace(a.Entity)) nodeKinds.TryAdd(a.Entity, "terminal");
        }

        ILookup<string, TraceSpan> spansBySvc = recentSpans.ToLookup(s => s.Service, StringComparer.OrdinalIgnoreCase);
        var nodes = new List<TopologyNodeRecord>(nodeKinds.Count);
        foreach ((string id, string kind) in nodeKinds.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            int alertCount = firing.Count(a =>
                string.Equals(a.Entity, id, StringComparison.OrdinalIgnoreCase)
                || string.Equals(a.WorkflowId, id, StringComparison.OrdinalIgnoreCase));
            bool hasCritical = firing.Any(a =>
                a.Severity == AlertSeverities.Critical
                && (string.Equals(a.Entity, id, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(a.WorkflowId, id, StringComparison.OrdinalIgnoreCase)));

            List<TraceSpan> svcSpans = [.. spansBySvc[id]];
            long calls = svcSpans.Count;
            long errs = svcSpans.Count(s => s.Status == "error");
            double errRate = calls > 0 ? Math.Round((double)errs / calls, 4) : 0;
            double[] durs = [.. svcSpans.Select(s => s.DurationMs).Order()];
            double p95 = durs.Length > 0 ? Math.Round(durs[Math.Clamp((int)Math.Ceiling(0.95 * durs.Length) - 1, 0, durs.Length - 1)], 1) : 0;

            string health = hasCritical || errRate >= 0.10 ? "critical"
                : alertCount > 0 || errRate >= 0.03 ? "warning"
                : "healthy";

            nodes.Add(new TopologyNodeRecord(id, kind, health, alertCount, errRate, p95, calls));
        }

        return new TopologyGraphRecord(workspace, nodes, edges);
    }

    public async Task<TopologyEdge> UpsertEdgeAsync(
        string workspace, string sourceNode, string sourceKind, string targetNode, string targetKind, string relation, CancellationToken ct)
    {
        string ws = workspace.Trim();
        string src = sourceNode.Trim();
        string dst = targetNode.Trim();
        string rel = string.IsNullOrWhiteSpace(relation) ? "calls" : relation.Trim().ToLowerInvariant();
        DateTimeOffset now = time.GetUtcNow();

        TopologyEdge? edge = await db.TopologyEdges.FirstOrDefaultAsync(
            e => e.Workspace == ws && e.SourceNode == src && e.TargetNode == dst && e.Relation == rel, ct);
        if (edge is null)
        {
            edge = new TopologyEdge
            {
                Id = Ids.NewUlid(now),
                Workspace = ws,
                SourceNode = src,
                SourceKind = string.IsNullOrWhiteSpace(sourceKind) ? "service" : sourceKind.Trim().ToLowerInvariant(),
                TargetNode = dst,
                TargetKind = string.IsNullOrWhiteSpace(targetKind) ? "service" : targetKind.Trim().ToLowerInvariant(),
                Relation = rel,
                Origin = "manual",
                LastSeenAt = now,
            };
            db.TopologyEdges.Add(edge);
        }
        else
        {
            edge.SourceKind = string.IsNullOrWhiteSpace(sourceKind) ? edge.SourceKind : sourceKind.Trim().ToLowerInvariant();
            edge.TargetKind = string.IsNullOrWhiteSpace(targetKind) ? edge.TargetKind : targetKind.Trim().ToLowerInvariant();
            edge.LastSeenAt = now;
        }
        await db.SaveChangesAsync(ct);
        return edge;
    }

    public async Task<bool> DeleteEdgeAsync(string id, CancellationToken ct)
    {
        TopologyEdge? edge = await db.TopologyEdges.FirstOrDefaultAsync(e => e.Id == id, ct);
        if (edge is null) return false;
        db.TopologyEdges.Remove(edge);
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<RootCauseAnalysisRecord> AnalyzeRcaAsync(string workspace, string? focusNode, int windowHours, CancellationToken ct)
    {
        TopologyGraphRecord graph = await GetGraphAsync(workspace, ct);
        DateTimeOffset since = time.GetUtcNow().AddHours(-Math.Clamp(windowHours, 1, 72));
        List<AlertInstance> firing = await db.AlertInstances.AsNoTracking()
            .Where(a => a.Workspace == workspace && a.State == AlertStates.Firing)
            .OrderByDescending(a => a.UpdatedAt).Take(50).ToListAsync(ct);
        List<ChangeEvent> changes = await db.ChangeEvents.AsNoTracking()
            .Where(c => c.Workspace == workspace && c.Ts >= since)
            .OrderByDescending(c => c.Ts).Take(20).ToListAsync(ct);
        return CausalRcaEngine.Analyze(workspace, graph.Nodes, graph.Edges, firing, changes, focusNode);
    }
}
