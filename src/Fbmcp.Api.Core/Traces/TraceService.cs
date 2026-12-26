// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Nodes;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.Core.Traces;

internal sealed record IngestSpanInput(
    string SpanId,
    string TraceId,
    string? ParentSpanId,
    string Service,
    string Operation,
    string? Kind,
    string? Status,
    string? StatusMessage,
    DateTimeOffset StartedAt,
    double DurationMs,
    string? Entity,
    JsonObject? Attributes);

internal sealed record ServiceRedMetrics(
    string Service,
    int RequestCount,
    int ErrorCount,
    double ErrorRate,
    double P50Ms,
    double P95Ms,
    double P99Ms,
    IReadOnlyList<string> TopOperations);

internal sealed record TraceSummaryRecord(
    string TraceId,
    string RootService,
    string RootOperation,
    DateTimeOffset StartedAt,
    double DurationMs,
    int SpanCount,
    int ErrorCount,
    IReadOnlyList<string> Services);

internal sealed record TraceDetailRecord(
    string TraceId,
    string Workspace,
    DateTimeOffset StartedAt,
    double TotalDurationMs,
    int ErrorCount,
    IReadOnlyList<TraceSpan> Spans,
    IReadOnlyList<string> CriticalPathSpanIds);

/// <summary>Ingests trace spans, computes RED metrics, builds trace waterfalls, and extracts critical paths.</summary>
internal sealed class TraceService(FbmcpDbContext db, TimeProvider time)
{
    public async Task<int> IngestAsync(string workspace, IReadOnlyList<IngestSpanInput> inputs, CancellationToken ct)
    {
        if (inputs.Count == 0) return 0;
        string ws = workspace.Trim();
        DateTimeOffset now = time.GetUtcNow();

        HashSet<string> incomingIds = [.. inputs.Select(i => i.SpanId.Trim()).Where(s => s.Length > 0)];
        HashSet<string> existingIds = [.. await db.TraceSpans.AsNoTracking()
            .Where(s => incomingIds.Contains(s.SpanId)).Select(s => s.SpanId).ToListAsync(ct)];

        var added = new List<TraceSpan>();
        foreach (IngestSpanInput inp in inputs)
        {
            string sid = inp.SpanId.Trim();
            string tid = inp.TraceId.Trim();
            if (sid.Length == 0 || tid.Length == 0 || !existingIds.Add(sid)) continue;
            var span = new TraceSpan
            {
                SpanId = sid.Length > 32 ? sid[..32] : sid,
                TraceId = tid.Length > 32 ? tid[..32] : tid,
                ParentSpanId = string.IsNullOrWhiteSpace(inp.ParentSpanId) ? null : inp.ParentSpanId.Trim(),
                Workspace = ws,
                Service = inp.Service.Trim(),
                Operation = inp.Operation.Trim(),
                Kind = string.IsNullOrWhiteSpace(inp.Kind) ? "internal" : inp.Kind.Trim().ToLowerInvariant(),
                Status = string.Equals(inp.Status, "error", StringComparison.OrdinalIgnoreCase) ? "error" : "ok",
                StatusMessage = string.IsNullOrWhiteSpace(inp.StatusMessage) ? null : inp.StatusMessage.Trim(),
                StartedAt = inp.StartedAt.ToUniversalTime(),
                DurationMs = Math.Max(0, inp.DurationMs),
                Entity = string.IsNullOrWhiteSpace(inp.Entity) ? null : inp.Entity.Trim(),
                Attributes = (inp.Attributes ?? new JsonObject()).ToJsonString(),
            };
            added.Add(span);
            db.TraceSpans.Add(span);
        }

        // Auto-discover caller -> callee service edges from parent/child spans in this batch.
        Dictionary<string, TraceSpan> byId = added.ToDictionary(s => s.SpanId, StringComparer.Ordinal);
        var edgeStats = new Dictionary<(string Src, string Dst), (long Calls, long Errors, double MaxMs)>();
        foreach (TraceSpan child in added)
        {
            if (string.IsNullOrWhiteSpace(child.ParentSpanId)) continue;
            if (!byId.TryGetValue(child.ParentSpanId, out TraceSpan? parent)) continue;
            if (string.Equals(parent.Service, child.Service, StringComparison.OrdinalIgnoreCase)) continue;
            var key = (parent.Service, child.Service);
            (long calls, long errs, double maxMs) = edgeStats.GetValueOrDefault(key);
            edgeStats[key] = (calls + 1, errs + (child.Status == "error" ? 1 : 0), Math.Max(maxMs, child.DurationMs));
        }

        if (edgeStats.Count > 0)
        {
            List<TopologyEdge> existingEdges = await db.TopologyEdges
                .Where(e => e.Workspace == ws && e.Relation == "calls").ToListAsync(ct);
            Dictionary<(string, string), TopologyEdge> edgeMap = existingEdges
                .ToDictionary(e => (e.SourceNode, e.TargetNode));
            foreach (((string src, string dst), (long calls, long errs, double maxMs)) in edgeStats)
            {
                if (edgeMap.TryGetValue((src, dst), out TopologyEdge? edge))
                {
                    edge.CallCount += calls;
                    edge.ErrorCount += errs;
                    edge.P95Ms = edge.P95Ms > 0 ? Math.Round((edge.P95Ms * 0.7) + (maxMs * 0.3), 1) : Math.Round(maxMs, 1);
                    edge.LastSeenAt = now;
                }
                else
                {
                    db.TopologyEdges.Add(new TopologyEdge
                    {
                        Id = Ids.NewUlid(now),
                        Workspace = ws,
                        SourceNode = src,
                        SourceKind = "service",
                        TargetNode = dst,
                        TargetKind = "service",
                        Relation = "calls",
                        Origin = "auto_trace",
                        CallCount = calls,
                        ErrorCount = errs,
                        P95Ms = Math.Round(maxMs, 1),
                        LastSeenAt = now,
                    });
                }
            }
        }

        await db.SaveChangesAsync(ct);
        return added.Count;
    }

    public async Task<IReadOnlyList<ServiceRedMetrics>> ListServicesAsync(
        string workspace, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct)
    {
        IQueryable<TraceSpan> q = db.TraceSpans.AsNoTracking().Where(s => s.Workspace == workspace);
        if (from is { } f) q = q.Where(s => s.StartedAt >= f.ToUniversalTime());
        if (to is { } t) q = q.Where(s => s.StartedAt <= t.ToUniversalTime());

        List<TraceSpan> spans = await q.OrderByDescending(s => s.StartedAt).Take(10_000).ToListAsync(ct);
        var result = new List<ServiceRedMetrics>();
        foreach (IGrouping<string, TraceSpan> g in spans.GroupBy(s => s.Service, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            List<TraceSpan> list = [.. g];
            double[] sorted = [.. list.Select(s => s.DurationMs).Order()];
            int errs = list.Count(s => s.Status == "error");
            List<string> topOps = [.. list.GroupBy(s => s.Operation, StringComparer.Ordinal)
                .OrderByDescending(og => og.Count()).Take(5).Select(og => og.Key)];
            result.Add(new ServiceRedMetrics(
                g.Key,
                list.Count,
                errs,
                list.Count > 0 ? Math.Round((double)errs / list.Count, 4) : 0,
                Math.Round(Percentile(sorted, 0.50), 1),
                Math.Round(Percentile(sorted, 0.95), 1),
                Math.Round(Percentile(sorted, 0.99), 1),
                topOps));
        }
        return [.. result.OrderByDescending(r => r.ErrorRate).ThenByDescending(r => r.RequestCount)];
    }

    public async Task<IReadOnlyList<TraceSummaryRecord>> ListTracesAsync(
        string workspace, string? service, string? status, double? minDurationMs,
        DateTimeOffset? from, DateTimeOffset? to, string? qText, int limit, CancellationToken ct)
    {
        IQueryable<TraceSpan> q = db.TraceSpans.AsNoTracking().Where(s => s.Workspace == workspace);
        if (from is { } f) q = q.Where(s => s.StartedAt >= f.ToUniversalTime());
        if (to is { } t) q = q.Where(s => s.StartedAt <= t.ToUniversalTime());

        List<TraceSpan> spans = await q.OrderByDescending(s => s.StartedAt).Take(5000).ToListAsync(ct);
        var summaries = new List<TraceSummaryRecord>();
        foreach (IGrouping<string, TraceSpan> grp in spans.GroupBy(s => s.TraceId, StringComparer.Ordinal))
        {
            List<TraceSpan> list = [.. grp.OrderBy(s => s.StartedAt)];
            TraceSpan root = list.FirstOrDefault(s => string.IsNullOrWhiteSpace(s.ParentSpanId)) ?? list[0];
            DateTimeOffset start = list[0].StartedAt;
            double totalMs = list.Max(s => (s.StartedAt - start).TotalMilliseconds + s.DurationMs);
            int errCount = list.Count(s => s.Status == "error");
            List<string> services = [.. list.Select(s => s.Service).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

            if (!string.IsNullOrWhiteSpace(service) && !services.Contains(service, StringComparer.OrdinalIgnoreCase)) continue;
            if (string.Equals(status, "error", StringComparison.OrdinalIgnoreCase) && errCount == 0) continue;
            if (string.Equals(status, "ok", StringComparison.OrdinalIgnoreCase) && errCount > 0) continue;
            if (minDurationMs is { } minD && totalMs < minD) continue;
            if (!string.IsNullOrWhiteSpace(qText))
            {
                string term = qText.Trim();
                bool hit = grp.Key.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || list.Any(s => s.Service.Contains(term, StringComparison.OrdinalIgnoreCase)
                        || s.Operation.Contains(term, StringComparison.OrdinalIgnoreCase));
                if (!hit) continue;
            }

            summaries.Add(new TraceSummaryRecord(
                grp.Key, root.Service, root.Operation, start, Math.Round(totalMs, 1), list.Count, errCount, services));
        }
        return [.. summaries.OrderByDescending(t => t.StartedAt).Take(Math.Clamp(limit, 1, 200))];
    }

    public async Task<TraceDetailRecord?> GetTraceAsync(string traceId, CancellationToken ct)
    {
        List<TraceSpan> spans = await db.TraceSpans.AsNoTracking()
            .Where(s => s.TraceId == traceId).OrderBy(s => s.StartedAt).ToListAsync(ct);
        if (spans.Count == 0) return null;
        DateTimeOffset start = spans[0].StartedAt;
        double totalMs = spans.Max(s => (s.StartedAt - start).TotalMilliseconds + s.DurationMs);
        int errs = spans.Count(s => s.Status == "error");
        IReadOnlyList<string> critical = ComputeCriticalPath(spans);
        return new TraceDetailRecord(traceId, spans[0].Workspace, start, Math.Round(totalMs, 1), errs, spans, critical);
    }

    /// <summary>Computes the critical path (the longest-finishing parent→child chain in the trace).</summary>
    internal static IReadOnlyList<string> ComputeCriticalPath(IReadOnlyList<TraceSpan> spans)
    {
        if (spans.Count == 0) return [];
        ILookup<string?, TraceSpan> byParent = spans.ToLookup(s => s.ParentSpanId, StringComparer.Ordinal);
        HashSet<string> ids = [.. spans.Select(s => s.SpanId)];
        TraceSpan root = spans.FirstOrDefault(s => string.IsNullOrWhiteSpace(s.ParentSpanId) || !ids.Contains(s.ParentSpanId!)) ?? spans[0];

        var path = new List<string> { root.SpanId };
        TraceSpan cur = root;
        var visited = new HashSet<string>(StringComparer.Ordinal) { cur.SpanId };
        while (true)
        {
            TraceSpan? slowestChild = byParent[cur.SpanId]
                .Where(c => !visited.Contains(c.SpanId))
                .OrderByDescending(c => c.DurationMs)
                .FirstOrDefault();
            if (slowestChild is null) break;
            visited.Add(slowestChild.SpanId);
            path.Add(slowestChild.SpanId);
            cur = slowestChild;
        }
        return path;
    }

    private static double Percentile(double[] sorted, double p)
    {
        if (sorted.Length == 0) return 0;
        int idx = (int)Math.Ceiling(p * sorted.Length) - 1;
        return sorted[Math.Clamp(idx, 0, sorted.Length - 1)];
    }
}
