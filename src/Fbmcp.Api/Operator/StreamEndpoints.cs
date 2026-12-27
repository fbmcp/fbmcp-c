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
/// Live updates for the portal as Server-Sent Events. The streams read the
/// database every second, so they work with one API instance or several. A reconnect sends
/// Last-Event-ID and loses nothing. The portal reads them with fetch (EventSource cannot send the token).
/// </summary>
internal static class StreamEndpoints
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(1);

    /// <summary>The most changes read at once.</summary>
    private const int Batch = 500;

    /// <summary>
    /// Up to when everything is sent, once a change of the moment <paramref name="at"/> is out. That moment counts only
    /// with its last change, so a reader that breaks off in the middle of it gets the whole moment again.
    /// </summary>
    private static DateTimeOffset Sent(DateTimeOffset before, DateTimeOffset at, DateTimeOffset? next) => next == at ? before : at;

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
                .OrderBy(w => w.UpdatedAt).Take(Batch).ToListAsync(ct);
            if (changed.Count == Batch)
            {
                // The next read starts after the last moment, so everything of that moment goes out now.
                DateTimeOffset last = changed[^1].UpdatedAt;
                changed.RemoveAll(w => w.UpdatedAt == last);
                changed.AddRange(await db.WorkItems.AsNoTracking().Where(w => w.UpdatedAt == last).ToListAsync(ct));
            }
            for (int i = 0; i < changed.Count; i++)
            {
                WorkItem w = changed[i];
                since = Sent(since, w.UpdatedAt, i + 1 < changed.Count ? changed[i + 1].UpdatedAt : null);
                yield return new SseItem<WorkItemDto>(WorkItemDto.From(w, hideStaff), "work") { EventId = since.ToString("O", CultureInfo.InvariantCulture) };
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
                .OrderBy(a => a.UpdatedAt).Take(Batch).ToListAsync(ct);
            if (changed.Count == Batch)
            {
                // One evaluation gives many alerts the same moment, and the next read starts after it.
                DateTimeOffset last = changed[^1].UpdatedAt;
                changed.RemoveAll(a => a.UpdatedAt == last);
                changed.AddRange(await db.AlertInstances.AsNoTracking().Where(a => a.UpdatedAt == last).ToListAsync(ct));
            }
            for (int i = 0; i < changed.Count; i++)
            {
                AlertInstance a = changed[i];
                since = Sent(since, a.UpdatedAt, i + 1 < changed.Count ? changed[i + 1].UpdatedAt : null);
                yield return new SseItem<AlertInstanceDto>(AlertInstanceDto.From(a), "alert") { EventId = since.ToString("O", CultureInfo.InvariantCulture) };
            }
            if (changed.Count == 0)
            {
                await Task.Delay(Tick, time, ct);
            }
        }
    }
}
