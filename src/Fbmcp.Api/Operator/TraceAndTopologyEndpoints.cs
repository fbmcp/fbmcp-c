// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fbmcp.Api.Auth;
using Fbmcp.Api.Core.Portal;
using Fbmcp.Api.Core.Topology;
using Fbmcp.Api.Core.Traces;
using Fbmcp.Api.Data;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace Fbmcp.Api.Operator;

internal sealed record IngestSpanItemRequest(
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

internal sealed record IngestTraceSpansRequest(string Workspace, IReadOnlyList<IngestSpanItemRequest> Spans);
internal sealed record IngestTraceSpansResponseDto(int Accepted);

internal sealed record ServiceRedDto(
    string Service,
    int RequestCount,
    int ErrorCount,
    double ErrorRate,
    double P50Ms,
    double P95Ms,
    double P99Ms,
    IReadOnlyList<string> TopOperations);

internal sealed record TraceSummaryDto(
    string TraceId,
    string RootService,
    string RootOperation,
    DateTimeOffset StartedAt,
    double DurationMs,
    int SpanCount,
    int ErrorCount,
    IReadOnlyList<string> Services);

internal sealed record TraceSpanDto(
    string SpanId,
    string TraceId,
    string? ParentSpanId,
    string Service,
    string Operation,
    string Kind,
    string Status,
    string? StatusMessage,
    DateTimeOffset StartedAt,
    double DurationMs,
    string? Entity,
    JsonNode? Attributes)
{
    internal static TraceSpanDto From(TraceSpan s)
    {
        JsonNode? attrs = null;
        if (!string.IsNullOrWhiteSpace(s.Attributes))
        {
            try { attrs = JsonNode.Parse(s.Attributes); }
            catch (JsonException) { }
        }
        return new(s.SpanId, s.TraceId, s.ParentSpanId, s.Service, s.Operation, s.Kind, s.Status, s.StatusMessage, s.StartedAt, s.DurationMs, s.Entity, attrs);
    }
}

internal sealed record TraceDetailDto(
    string TraceId,
    string Workspace,
    DateTimeOffset StartedAt,
    double TotalDurationMs,
    int ErrorCount,
    IReadOnlyList<TraceSpanDto> Spans,
    IReadOnlyList<string> CriticalPathSpanIds);

internal sealed record TopologyNodeDto(
    string Id,
    string Kind,
    string Health,
    int FiringAlerts,
    double ErrorRate,
    double P95Ms,
    long CallCount);

internal sealed record TopologyEdgeDto(
    string Id,
    string SourceNode,
    string SourceKind,
    string TargetNode,
    string TargetKind,
    string Relation,
    string Origin,
    long CallCount,
    long ErrorCount,
    double P95Ms,
    DateTimeOffset LastSeenAt)
{
    internal static TopologyEdgeDto From(TopologyEdge e) => new(
        e.Id, e.SourceNode, e.SourceKind, e.TargetNode, e.TargetKind,
        e.Relation, e.Origin, e.CallCount, e.ErrorCount, e.P95Ms, e.LastSeenAt);
}

internal sealed record TopologyGraphDto(
    string Workspace,
    IReadOnlyList<TopologyNodeDto> Nodes,
    IReadOnlyList<TopologyEdgeDto> Edges);

internal sealed record UpsertTopologyEdgeRequest(
    string Workspace,
    string SourceNode,
    string? SourceKind,
    string TargetNode,
    string? TargetKind,
    string? Relation);

internal sealed record RcaSuspectDto(
    string Node,
    string Kind,
    double Confidence,
    string Reason,
    int FiringAlerts,
    double ErrorRate,
    int BlastCount);

internal sealed record RootCauseAnalysisDto(
    string Workspace,
    RcaSuspectDto? PrimarySuspect,
    string Summary,
    IReadOnlyList<RcaSuspectDto> RootCauses,
    IReadOnlyList<string> Symptoms,
    IReadOnlyList<string> BlastRadius,
    IReadOnlyList<ChangeEventDto> RecentChanges,
    IReadOnlyList<AlertInstanceDto> FiringAlerts);

/// <summary>Operator endpoints for Distributed Tracing, Service/Entity Topology, and Causal Root Cause Analysis.</summary>
internal static class TraceAndTopologyEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        RouteGroupBuilder traces = api.MapGroup("/traces").WithTags("Traces");
        traces.MapPost("/spans", IngestSpans).WithName("ingestTraceSpans").RequireAuthorization(Policies.Operator);
        traces.MapPost("/otlp", IngestOtlpJson).WithName("ingestOtlpTraces").RequireAuthorization(Policies.Operator);
        traces.MapGet("/services", ListServices).WithName("listTraceServices").RequireAuthorization(Policies.Viewer);
        traces.MapGet("", ListTraces).WithName("listTraces").RequireAuthorization(Policies.Viewer);
        traces.MapGet("/{traceId}", GetTrace).WithName("getTrace").RequireAuthorization(Policies.Viewer);

        RouteGroupBuilder topo = api.MapGroup("/topology").WithTags("Topology");
        topo.MapGet("", GetTopology).WithName("getTopology").RequireAuthorization(Policies.Viewer);
        topo.MapPost("/edges", UpsertEdge).WithName("upsertTopologyEdge").RequireAuthorization(Policies.Operator);
        topo.MapDelete("/edges/{id}", DeleteEdge).WithName("deleteTopologyEdge").RequireAuthorization(Policies.Operator);
        topo.MapGet("/rca", AnalyzeRca).WithName("analyzeRootCause").RequireAuthorization(Policies.Viewer);
    }

    private static async Task<Results<Ok<IngestTraceSpansResponseDto>, ValidationProblem>> IngestSpans(
        [FromBody] IngestTraceSpansRequest body, TraceService svc, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(body.Workspace))
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["workspace"] = ["Workspace is required."] });
        List<IngestSpanInput> mapped = [.. (body.Spans ?? []).Select(s => new IngestSpanInput(
            s.SpanId, s.TraceId, s.ParentSpanId, s.Service, s.Operation, s.Kind, s.Status,
            s.StatusMessage, s.StartedAt, s.DurationMs, s.Entity, s.Attributes))];
        int accepted = await svc.IngestAsync(body.Workspace, mapped, ct);
        return TypedResults.Ok(new IngestTraceSpansResponseDto(accepted));
    }

    /// <summary>
    /// Standard OTLP/HTTP JSON trace ingest (<c>ExportTraceServiceRequest</c> with <c>resourceSpans</c>)
    /// mapped into the native trace store for OpenTelemetry Collector interoperability.
    /// </summary>
    private static async Task<Results<Ok<IngestTraceSpansResponseDto>, ValidationProblem>> IngestOtlpJson(
        [FromBody] JsonObject payload, [FromQuery] string? workspace, TraceService svc, CancellationToken ct)
    {
        Dictionary<string, List<IngestSpanInput>> byWorkspace = OtlpTraceParser.ParseResourceSpans(
            payload, string.IsNullOrWhiteSpace(workspace) ? "monitoring" : workspace.Trim());
        int accepted = 0;
        foreach ((string ws, List<IngestSpanInput> spans) in byWorkspace)
        {
            if (spans.Count > 0)
            {
                accepted += await svc.IngestAsync(ws, spans, ct);
            }
        }
        return TypedResults.Ok(new IngestTraceSpansResponseDto(accepted));
    }

    private static async Task<Ok<IReadOnlyList<ServiceRedDto>>> ListServices(
        string workspace, DateTimeOffset? from, DateTimeOffset? to, TraceService svc, CancellationToken ct)
    {
        IReadOnlyList<ServiceRedMetrics> rows = await svc.ListServicesAsync(workspace, from, to, ct);
        return TypedResults.Ok<IReadOnlyList<ServiceRedDto>>([.. rows.Select(r =>
            new ServiceRedDto(r.Service, r.RequestCount, r.ErrorCount, r.ErrorRate, r.P50Ms, r.P95Ms, r.P99Ms, r.TopOperations))]);
    }

    private static async Task<Ok<IReadOnlyList<TraceSummaryDto>>> ListTraces(
        string workspace, string? service, string? status, double? minDurationMs,
        DateTimeOffset? from, DateTimeOffset? to, string? q, int? limit, TraceService svc, CancellationToken ct)
    {
        IReadOnlyList<TraceSummaryRecord> rows = await svc.ListTracesAsync(workspace, service, status, minDurationMs, from, to, q, limit ?? 100, ct);
        return TypedResults.Ok<IReadOnlyList<TraceSummaryDto>>([.. rows.Select(r =>
            new TraceSummaryDto(r.TraceId, r.RootService, r.RootOperation, r.StartedAt, r.DurationMs, r.SpanCount, r.ErrorCount, r.Services))]);
    }

    private static async Task<Results<Ok<TraceDetailDto>, NotFound>> GetTrace(string traceId, TraceService svc, CancellationToken ct)
    {
        if (await svc.GetTraceAsync(traceId, ct) is not { } rec) return TypedResults.NotFound();
        return TypedResults.Ok(new TraceDetailDto(
            rec.TraceId, rec.Workspace, rec.StartedAt, rec.TotalDurationMs, rec.ErrorCount,
            [.. rec.Spans.Select(TraceSpanDto.From)], rec.CriticalPathSpanIds));
    }

    private static async Task<Ok<TopologyGraphDto>> GetTopology(string workspace, TopologyService svc, CancellationToken ct)
    {
        TopologyGraphRecord g = await svc.GetGraphAsync(workspace, ct);
        return TypedResults.Ok(new TopologyGraphDto(
            g.Workspace,
            [.. g.Nodes.Select(n => new TopologyNodeDto(n.Id, n.Kind, n.Health, n.FiringAlerts, n.ErrorRate, n.P95Ms, n.CallCount))],
            [.. g.Edges.Select(TopologyEdgeDto.From)]));
    }

    private static async Task<Results<Ok<TopologyEdgeDto>, ValidationProblem>> UpsertEdge(
        [FromBody] UpsertTopologyEdgeRequest body, ClaimsPrincipal principal, TopologyService svc, PortalActionLog log, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(body.Workspace)) errors["workspace"] = ["Workspace is required."];
        if (string.IsNullOrWhiteSpace(body.SourceNode)) errors["sourceNode"] = ["Source node is required."];
        if (string.IsNullOrWhiteSpace(body.TargetNode)) errors["targetNode"] = ["Target node is required."];
        if (errors.Count > 0) return TypedResults.ValidationProblem(errors);

        TopologyEdge edge = await svc.UpsertEdgeAsync(
            body.Workspace, body.SourceNode, body.SourceKind ?? "service", body.TargetNode, body.TargetKind ?? "service", body.Relation ?? "calls", ct);
        await log.RecordAsync(PortalUserClaims.Of(principal), "topology-edge.stored", "topology", edge.Id, null, ct);
        return TypedResults.Ok(TopologyEdgeDto.From(edge));
    }

    private static async Task<Results<NoContent, NotFound>> DeleteEdge(
        string id, ClaimsPrincipal principal, TopologyService svc, PortalActionLog log, CancellationToken ct)
    {
        if (!await svc.DeleteEdgeAsync(id, ct)) return TypedResults.NotFound();
        await log.RecordAsync(PortalUserClaims.Of(principal), "topology-edge.deleted", "topology", id, null, ct);
        return TypedResults.NoContent();
    }

    private static async Task<Ok<RootCauseAnalysisDto>> AnalyzeRca(
        string workspace, string? focusNode, int? windowHours, TopologyService svc, CancellationToken ct)
    {
        RootCauseAnalysisRecord r = await svc.AnalyzeRcaAsync(workspace, focusNode, windowHours ?? 2, ct);
        RcaSuspectDto? MapSuspect(RcaSuspectRecord? s) => s is null ? null :
            new RcaSuspectDto(s.Node, s.Kind, s.Confidence, s.Reason, s.FiringAlerts, s.ErrorRate, s.UpstreamDepth);
        return TypedResults.Ok(new RootCauseAnalysisDto(
            r.Workspace,
            MapSuspect(r.PrimarySuspect),
            r.Summary,
            [.. r.RootCauses.Select(s => MapSuspect(s)!)],
            r.Symptoms,
            r.BlastRadius,
            [.. r.RecentChanges.Select(ChangeEventDto.From)],
            [.. r.FiringAlerts.Select(AlertInstanceDto.From)]));
    }
}
