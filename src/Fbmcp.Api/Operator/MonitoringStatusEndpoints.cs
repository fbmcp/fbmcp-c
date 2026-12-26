// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using Fbmcp.Api.Auth;
using Fbmcp.Api.Core.Agents;
using Fbmcp.Api.Core.Alerts;
using Fbmcp.Api.Data;
using Fbmcp.Auth;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.Operator;

/// <summary>
/// Server-side Monitoring health, verdict, and Prometheus metrics endpoints for headless consumers, MCP tools, OEM UIs, and daph.
/// </summary>
internal static class MonitoringStatusEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        RouteGroupBuilder g = api.MapGroup("/monitoring").WithTags("Monitoring").RequireAuthorization(Policies.Viewer);
        g.MapGet("/status", ListStatus).WithName("listMonitoringStatus");
        g.MapGet("/{workspace}/status", GetStatus).WithName("getMonitoringStatus");
        g.MapGet("/metrics", PrometheusMetrics).WithName("getMonitoringMetrics");
    }

    private static async Task<Ok<IReadOnlyList<MonitoringWorkspaceStatus>>> ListStatus(
        ClaimsPrincipal p, MonitoringStatusService status, CancellationToken ct)
    {
        AuthUser user = p.User();
        IReadOnlyList<MonitoringWorkspaceStatus> list = await status.ListAsync(user.AllowsWorkspace, ct);
        return TypedResults.Ok(list);
    }

    private static async Task<Results<Ok<MonitoringWorkspaceStatus>, NotFound, ForbidHttpResult>> GetStatus(
        string workspace, ClaimsPrincipal p, MonitoringStatusService status, CancellationToken ct)
    {
        AuthUser user = p.User();
        if (!user.AllowsWorkspace(workspace))
        {
            return TypedResults.Forbid();
        }
        MonitoringWorkspaceStatus? item = await status.GetAsync(workspace, ct);
        return item is null ? TypedResults.NotFound() : TypedResults.Ok(item);
    }

    /// <summary>Prometheus text exposition format (0.0.4) for monitoring KPIs, firing alerts, entities, and agent health.</summary>
    private static async Task<IResult> PrometheusMetrics(
        ClaimsPrincipal p, MonitoringStatusService status, FbmcpDbContext db, AgentRegistry registry, CancellationToken ct)
    {
        AuthUser user = p.User();
        IReadOnlyList<MonitoringWorkspaceStatus> list = await status.ListAsync(user.AllowsWorkspace, ct);
        List<Agent> agents = await db.Agents.AsNoTracking().Where(a => !a.Disabled).ToListAsync(ct);
        int online = agents.Count(registry.IsOnline);
        int offline = agents.Count - online;

        string text = MonitoringStatusService.FormatPrometheus(list, online, offline);
        return Results.Text(text, "text/plain; version=0.0.4; charset=utf-8");
    }
}
