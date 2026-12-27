// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using Fbmcp.Api.Auth;
using Fbmcp.Api.Core.Runs;
using Fbmcp.Api.Core;
using Fbmcp.Api.Data;
using Fbmcp.Api.Hosting;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Fbmcp.Api.Operator;

/// <summary>
/// Live updates for the portal as Server-Sent Events (docs/features/live-updates.md). The streams read the
/// database every second, so they work with one API instance or several. A reconnect sends
/// Last-Event-ID and loses nothing. The portal reads them with fetch (EventSource cannot send the token).
/// </summary>
internal static class StreamEndpoints
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(1);

    public static void Map(RouteGroupBuilder api, bool monitoring)
    {
        RouteGroupBuilder g = api.MapGroup("/stream").WithTags("Live updates").RequireAuthorization(Policies.Viewer);
        g.MapGet("/runs/{runId}", RunStream).WithName("streamRunEvents");
        g.MapGet("/work", WorkStream).WithName("streamWork");
        if (monitoring)
        {
            g.MapGet("/alerts", AlertStream).WithName("streamAlerts");
        }
    }

    /// <summary>The run's events after Last-Event-ID (a seq). Ends after run.result.</summary>
    private static ServerSentEventsResult<RunEventDto> RunStream(
        string runId, HttpContext http, FbmcpDbContext db, TimeProvider time, CancellationToken ct)
    {
        long after = long.TryParse(http.Request.Headers["Last-Event-ID"], NumberStyles.Integer, CultureInfo.InvariantCulture, out long l) ? l : 0;
        return TypedResults.ServerSentEvents(RunEvents(runId, after, db, time, ct));
    }

    private static async IAsyncEnumerable<SseItem<RunEventDto>> RunEvents(
        string runId, long after, FbmcpDbContext db, TimeProvider time, [EnumeratorCancellation] CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            List<RunEvent> events = await db.RunEvents.AsNoTracking().Where(e => e.RunId == runId && e.Seq > after)
                .OrderBy(e => e.Seq).Take(500).ToListAsync(ct);
            foreach (RunEvent e in events)
            {
                after = e.Seq;
                yield return new SseItem<RunEventDto>(RunEventDto.From(e), "run-event") { EventId = e.Seq.ToString(CultureInfo.InvariantCulture) };
                if (e.Type == RunService.ResultType)
                {
                    yield break;
                }
            }
            if (events.Count == 0)
            {
                await Task.Delay(Tick, time, ct);
            }
        }
    }

    /// <summary>Work items as they change, after Last-Event-ID (an updated_at time, ISO 8601).</summary>
    private static ServerSentEventsResult<WorkItemDto> WorkStream(
        HttpContext http, FbmcpDbContext db, IOptions<AccessOptions> access, TimeProvider time, CancellationToken ct)
    {
        DateTimeOffset since = DateTimeOffset.TryParse(http.Request.Headers["Last-Event-ID"], CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset t) ? t : time.GetUtcNow();
        return TypedResults.ServerSentEvents(WorkChanges(since, access.Value.HidesStaff(http.User), db, time, ct));
    }

    private static async IAsyncEnumerable<SseItem<WorkItemDto>> WorkChanges(
        DateTimeOffset since, bool hideStaff, FbmcpDbContext db, TimeProvider time, [EnumeratorCancellation] CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            List<WorkItem> changed = await db.WorkItems.AsNoTracking().Where(w => w.UpdatedAt > since)
                .OrderBy(w => w.UpdatedAt).Take(500).ToListAsync(ct);
            foreach (WorkItem w in changed)
            {
                since = w.UpdatedAt;
                yield return new SseItem<WorkItemDto>(WorkItemDto.From(w, hideStaff), "work") { EventId = w.UpdatedAt.ToString("O", CultureInfo.InvariantCulture) };
            }
            if (changed.Count == 0)
            {
                await Task.Delay(Tick, time, ct);
            }
        }
    }

    /// <summary>Alert instances as they transition, after Last-Event-ID (an updated_at time, ISO 8601).</summary>
    private static ServerSentEventsResult<AlertInstanceDto> AlertStream(HttpContext http, FbmcpDbContext db, TimeProvider time, CancellationToken ct)
    {
        DateTimeOffset since = DateTimeOffset.TryParse(http.Request.Headers["Last-Event-ID"], CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset t) ? t : time.GetUtcNow();
        return TypedResults.ServerSentEvents(AlertChanges(since, db, time, ct));
    }

    private static async IAsyncEnumerable<SseItem<AlertInstanceDto>> AlertChanges(
        DateTimeOffset since, FbmcpDbContext db, TimeProvider time, [EnumeratorCancellation] CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            List<AlertInstance> changed = await db.AlertInstances.AsNoTracking().Where(a => a.UpdatedAt > since)
                .OrderBy(a => a.UpdatedAt).Take(200).ToListAsync(ct);
            foreach (AlertInstance a in changed)
            {
                since = a.UpdatedAt;
                yield return new SseItem<AlertInstanceDto>(AlertInstanceDto.From(a), "alert") { EventId = a.UpdatedAt.ToString("O", CultureInfo.InvariantCulture) };
            }
            if (changed.Count == 0)
            {
                await Task.Delay(Tick, time, ct);
            }
        }
    }
}
