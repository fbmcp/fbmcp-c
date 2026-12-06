// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.RegularExpressions;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.Core.Portal;

/// <summary>One usage event as the browser sends it.</summary>
internal sealed record UsageEventInput(DateTimeOffset Time, string Kind, string Page, string? Section, string? Name, string? Target, int? Seconds);

internal sealed record UsageUserStat(string UserId, string UserName, long Seconds, int Sessions, int Actions, DateTimeOffset LastSeen, string? TopPage);

internal sealed record UsagePageStat(string Page, string Section, long Seconds, int Views, int Users);

internal sealed record UsageDayStat(DateOnly Day, long Seconds, int Users);

internal sealed record UsageActionStat(string Name, string Target, int Count, int Users);

internal sealed record UsageSessionStat(string SessionId, DateTimeOffset Start, DateTimeOffset End, long Seconds, int Pages, int Actions);

internal sealed record UsageReport(
    DateTimeOffset From, DateTimeOffset To, long TotalSeconds, int Sessions, int ActiveUsers,
    IReadOnlyList<UsageUserStat> Users, IReadOnlyList<UsagePageStat> Pages, IReadOnlyList<UsageDayStat> Days,
    IReadOnlyList<UsageActionStat> Actions, IReadOnlyList<UsageSessionStat> RecentSessions);

/// <summary>Stores and reports portal usage (docs/features/usage.md). Time spent is only what the browser measured while the user was active.</summary>
internal sealed partial class UsageService(FbmcpDbContext db, TimeProvider time)
{
    public const int MaxEvents = 100;
    public const int MaxSeconds = 3600;
    public const int MaxRangeDays = 366;
    private static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);
    private static readonly TimeSpan MaxAhead = TimeSpan.FromMinutes(5);

    [GeneratedRegex("^[A-Za-z0-9-]{1,64}$")]
    private static partial Regex SessionIdPattern();

    [GeneratedRegex("^[a-z][a-z0-9-]{0,31}$")]
    private static partial Regex PagePattern();

    [GeneratedRegex(@"^[a-z][a-z0-9._-]{0,63}$")]
    private static partial Regex NamePattern();

    /// <summary>The problems of a batch, by field. Empty: it can be stored.</summary>
    public IReadOnlyDictionary<string, string[]> Validate(string? sessionId, IReadOnlyList<UsageEventInput>? events)
    {
        var errors = new Dictionary<string, string[]>();
        if (sessionId is null || !SessionIdPattern().IsMatch(sessionId))
        {
            errors["sessionId"] = ["1-64 letters, digits or '-'"];
        }
        if (events is null || events.Count is 0 or > MaxEvents)
        {
            errors["events"] = [$"1-{MaxEvents} events"];
            return errors;
        }
        DateTimeOffset now = time.GetUtcNow();
        for (int i = 0; i < events.Count; i++)
        {
            string? problem = Problem(events[i], now);
            if (problem is not null)
            {
                errors[$"events[{i}]"] = [problem];
                break;
            }
        }
        return errors;
    }

    private static string? Problem(UsageEventInput e, DateTimeOffset now)
    {
        if (e is null) return "required";
        if (e.Time < now - MaxAge || e.Time > now + MaxAhead) return "time must be within the last 7 days";
        if (e.Kind is not ("view" or "action")) return "kind must be view or action";
        if (e.Page is null || !PagePattern().IsMatch(e.Page)) return "page: lowercase letters, digits and '-', up to 32";
        if (!string.IsNullOrEmpty(e.Section) && !PagePattern().IsMatch(e.Section)) return "section: lowercase letters, digits and '-', up to 32";
        if (e.Target is { Length: > 128 } || (e.Target?.Any(char.IsControl) ?? false)) return "target: up to 128 characters, no control characters";
        if (e.Kind == "view")
        {
            return e.Seconds is >= 1 and <= MaxSeconds ? null : $"seconds must be 1-{MaxSeconds}";
        }
        return e.Name is not null && NamePattern().IsMatch(e.Name) ? null : "name: lowercase letters, digits, '.', '_' and '-', up to 64";
    }

    public async Task RecordAsync(PortalUser user, string sessionId, IReadOnlyList<UsageEventInput> events, CancellationToken ct)
    {
        foreach (UsageEventInput e in events)
        {
            db.UsageEvents.Add(new UsageEvent
            {
                Time = e.Time,
                UserId = user.Id,
                UserName = user.Name.Length > 256 ? user.Name[..256] : user.Name,
                SessionId = sessionId,
                Kind = e.Kind,
                Page = e.Page,
                Section = e.Section ?? "",
                Name = e.Kind == "action" ? e.Name! : "",
                Target = e.Target ?? "",
                Seconds = e.Kind == "view" ? e.Seconds!.Value : 0,
            });
        }
        await db.SaveChangesAsync(ct);
    }

    /// <summary>What was done between from and to, for everyone or one user.</summary>
    public async Task<UsageReport> ReportAsync(DateTimeOffset from, DateTimeOffset to, string? userId, CancellationToken ct)
    {
        IQueryable<UsageEvent> events = db.UsageEvents.AsNoTracking().Where(e => e.Time >= from && e.Time < to);
        if (!string.IsNullOrEmpty(userId))
        {
            events = events.Where(e => e.UserId == userId);
        }
        IQueryable<UsageEvent> views = events.Where(e => e.Kind == "view");
        IQueryable<UsageEvent> actions = events.Where(e => e.Kind == "action");

        long total = await views.SumAsync(e => (long?)e.Seconds, ct) ?? 0;
        int sessions = await events.Select(e => e.SessionId).Distinct().CountAsync(ct);
        int activeUsers = await events.Select(e => e.UserId).Distinct().CountAsync(ct);

        var users = (await events.GroupBy(e => e.UserId).Select(g => new
        {
            UserId = g.Key,
            UserName = g.Max(e => e.UserName)!,
            Seconds = g.Where(e => e.Kind == "view").Sum(e => (long)e.Seconds),
            Sessions = g.Select(e => e.SessionId).Distinct().Count(),
            Actions = g.Count(e => e.Kind == "action"),
            LastSeen = g.Max(e => e.Time),
        }).ToListAsync(ct)).OrderByDescending(u => u.Seconds).Take(500).ToList();

        var pagesByUser = await views.GroupBy(e => new { e.UserId, e.Page }).Select(g => new { g.Key.UserId, g.Key.Page, Seconds = g.Sum(e => (long)e.Seconds) }).ToListAsync(ct);
        Dictionary<string, string> topPage = pagesByUser.GroupBy(p => p.UserId).ToDictionary(g => g.Key, g => g.OrderByDescending(p => p.Seconds).First().Page);

        List<UsagePageStat> pages = (await views.GroupBy(e => new { e.Page, e.Section }).Select(g => new UsagePageStat(
            g.Key.Page, g.Key.Section, g.Sum(e => (long)e.Seconds), g.Count(), g.Select(e => e.UserId).Distinct().Count()))
            .ToListAsync(ct)).OrderByDescending(p => p.Seconds).Take(200).ToList();

        // Days in UTC, grouped by the date parts of the instant in the database.
        var daysRaw = await views.GroupBy(e => new { e.Time.UtcDateTime.Year, e.Time.UtcDateTime.Month, e.Time.UtcDateTime.Day }).Select(g => new
        {
            g.Key.Year,
            g.Key.Month,
            g.Key.Day,
            Seconds = g.Sum(e => (long)e.Seconds),
            Users = g.Select(e => e.UserId).Distinct().Count(),
        }).ToListAsync(ct);
        List<UsageDayStat> days = daysRaw.Select(d => new UsageDayStat(new DateOnly(d.Year, d.Month, d.Day), d.Seconds, d.Users)).OrderBy(d => d.Day).ToList();

        List<UsageActionStat> actionStats = (await actions.GroupBy(e => new { e.Name, e.Target }).Select(g => new UsageActionStat(
            g.Key.Name, g.Key.Target, g.Count(), g.Select(e => e.UserId).Distinct().Count()))
            .ToListAsync(ct)).OrderByDescending(a => a.Count).Take(200).ToList();

        List<UsageSessionStat> recent = [];
        if (!string.IsNullOrEmpty(userId))
        {
            recent = (await events.GroupBy(e => e.SessionId).Select(g => new
            {
                SessionId = g.Key,
                Start = g.Min(e => e.Time),
                End = g.Max(e => e.Time),
                Seconds = g.Where(e => e.Kind == "view").Sum(e => (long)e.Seconds),
                Pages = g.Where(e => e.Kind == "view").Select(e => e.Page).Distinct().Count(),
                Actions = g.Count(e => e.Kind == "action"),
            }).ToListAsync(ct)).OrderByDescending(s => s.End).Take(50)
                .Select(s => new UsageSessionStat(s.SessionId, s.Start, s.End, s.Seconds, s.Pages, s.Actions)).ToList();
        }

        return new UsageReport(from, to, total, sessions, activeUsers,
            users.Select(u => new UsageUserStat(u.UserId, u.UserName, u.Seconds, u.Sessions, u.Actions, u.LastSeen, topPage.GetValueOrDefault(u.UserId))).ToList(),
            pages, days, actionStats, recent);
    }
}
