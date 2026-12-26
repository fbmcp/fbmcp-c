// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Nodes;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.Core.Alerts;

internal sealed record AlertQuery(string? Workspace, string? State, string? Severity, string? Entity, string? WorkflowId, string? Q, int Limit = 200);

internal sealed record AlertWorkspaceSummary(string Workspace, int FiringCritical, int FiringWarning, int FiringInfo, int Pending, int Acknowledged, int Silenced);

internal sealed record AlertDetailRecord(
    AlertInstance Alert,
    IReadOnlyList<AlertTransition> Transitions,
    IReadOnlyList<NotificationDelivery> Deliveries);

internal sealed record CreateSilenceInput(
    string? Workspace,
    IReadOnlyList<string>? WorkflowIds,
    IReadOnlyList<string>? Entities,
    IReadOnlyList<string>? RuleNames,
    IReadOnlyList<string>? Severities,
    string Comment,
    DateTimeOffset StartsAt,
    DateTimeOffset EndsAt);

internal sealed record SaveChannelInput(
    string Name,
    string Kind,
    bool Enabled,
    JsonObject? Config,
    string? Secret);

internal sealed record SaveRouteItem(
    string? Id,
    string Name,
    bool Enabled,
    string? Workspace,
    IReadOnlyList<string>? WorkflowIds,
    IReadOnlyList<string>? Severities,
    IReadOnlyList<string>? ChannelIds,
    bool AutoCreateIncident,
    bool AutoResolveIncident,
    int RepeatIntervalMin,
    int GroupWaitSec);

internal sealed record RoutesDocument(IReadOnlyList<NotificationRoute> Routes, int Version)
{
    public string ETag => $"\"r{Version}\"";
}

internal sealed record CreateChangeEventInput(
    string Workspace,
    DateTimeOffset? Ts,
    string Kind,
    string Title,
    string? Version,
    string? Actor,
    string? Url,
    IReadOnlyList<string>? WorkflowIds,
    string? Entity,
    JsonObject? Metadata);

/// <summary>Application service for alerts, silences, notification channels/routes, and change markers.</summary>
internal sealed class AlertService(FbmcpDbContext db, NotificationDispatcher dispatcher, TimeProvider time)
{
    public async Task<IReadOnlyList<AlertInstance>> ListAlertsAsync(AlertQuery q, CancellationToken ct)
    {
        IQueryable<AlertInstance> query = db.AlertInstances.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(q.Workspace)) query = query.Where(a => a.Workspace == q.Workspace);
        if (!string.IsNullOrWhiteSpace(q.State)) query = query.Where(a => a.State == q.State);
        if (!string.IsNullOrWhiteSpace(q.Severity)) query = query.Where(a => a.Severity == q.Severity);
        if (!string.IsNullOrWhiteSpace(q.Entity)) query = query.Where(a => a.Entity == q.Entity);
        if (!string.IsNullOrWhiteSpace(q.WorkflowId)) query = query.Where(a => a.WorkflowId == q.WorkflowId);
        if (!string.IsNullOrWhiteSpace(q.Q))
        {
            string pattern = $"%{q.Q.Trim()}%";
            query = query.Where(a => EF.Functions.ILike(a.Title, pattern) || EF.Functions.ILike(a.Summary, pattern) || (a.Entity != null && EF.Functions.ILike(a.Entity, pattern)));
        }
        int limit = Math.Clamp(q.Limit, 1, 500);
        return await query
            .OrderBy(a => a.State == AlertStates.Firing ? 0 : a.State == AlertStates.Acknowledged ? 1 : a.State == AlertStates.Pending ? 2 : 3)
            .ThenBy(a => a.Severity == AlertSeverities.Critical ? 0 : a.Severity == AlertSeverities.Warning ? 1 : 2)
            .ThenByDescending(a => a.UpdatedAt)
            .Take(limit)
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<AlertWorkspaceSummary>> SummaryAsync(string? workspace, CancellationToken ct)
    {
        IQueryable<AlertInstance> query = db.AlertInstances.AsNoTracking().Where(a => a.State != AlertStates.Resolved);
        if (!string.IsNullOrWhiteSpace(workspace)) query = query.Where(a => a.Workspace == workspace);
        List<AlertInstance> active = await query.ToListAsync(ct);
        return [.. active.GroupBy(a => a.Workspace, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new AlertWorkspaceSummary(
                g.Key,
                g.Count(a => a.State == AlertStates.Firing && a.Severity == AlertSeverities.Critical && a.SilencedBy is null),
                g.Count(a => a.State == AlertStates.Firing && a.Severity == AlertSeverities.Warning && a.SilencedBy is null),
                g.Count(a => a.State == AlertStates.Firing && a.Severity == AlertSeverities.Info && a.SilencedBy is null),
                g.Count(a => a.State == AlertStates.Pending),
                g.Count(a => a.State == AlertStates.Acknowledged),
                g.Count(a => a.SilencedBy is not null)))];
    }

    public async Task<AlertDetailRecord?> GetAlertAsync(string id, CancellationToken ct)
    {
        AlertInstance? alert = await db.AlertInstances.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id, ct);
        if (alert is null) return null;
        List<AlertTransition> transitions = await db.AlertTransitions.AsNoTracking()
            .Where(t => t.AlertId == id).OrderByDescending(t => t.At).Take(100).ToListAsync(ct);
        List<NotificationDelivery> deliveries = await db.NotificationDeliveries.AsNoTracking()
            .Where(d => d.AlertId == id).OrderByDescending(d => d.At).Take(100).ToListAsync(ct);
        return new AlertDetailRecord(alert, transitions, deliveries);
    }

    public async Task<AlertInstance?> AcknowledgeAsync(string id, string actor, string? note, CancellationToken ct)
    {
        AlertInstance? alert = await db.AlertInstances.FirstOrDefaultAsync(a => a.Id == id, ct);
        if (alert is null) return null;
        if (alert.State == AlertStates.Resolved) return alert;
        DateTimeOffset now = time.GetUtcNow();
        string prev = alert.State;
        alert.State = AlertStates.Acknowledged;
        alert.AcknowledgedAt = now;
        alert.AcknowledgedBy = actor;
        alert.UpdatedAt = now;
        db.AlertTransitions.Add(new AlertTransition
        {
            AlertId = alert.Id,
            FromState = prev,
            ToState = AlertStates.Acknowledged,
            Actor = actor,
            Note = TrimNote(note),
            At = now,
        });
        await db.SaveChangesAsync(ct);
        return alert;
    }

    public async Task<AlertInstance?> ResolveAsync(string id, string actor, string? note, CancellationToken ct)
    {
        AlertInstance? alert = await db.AlertInstances.FirstOrDefaultAsync(a => a.Id == id, ct);
        if (alert is null) return null;
        if (alert.State == AlertStates.Resolved) return alert;
        DateTimeOffset now = time.GetUtcNow();
        string prev = alert.State;
        alert.State = AlertStates.Resolved;
        alert.ResolvedAt = now;
        alert.ResolvedBy = actor;
        alert.ClearSince = null;
        alert.UpdatedAt = now;
        db.AlertTransitions.Add(new AlertTransition
        {
            AlertId = alert.Id,
            FromState = prev,
            ToState = AlertStates.Resolved,
            Actor = actor,
            Note = TrimNote(note),
            At = now,
        });
        await db.SaveChangesAsync(ct);
        return alert;
    }

    // ── Silences ───────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<AlertSilence>> ListSilencesAsync(bool includeExpired, CancellationToken ct)
    {
        DateTimeOffset now = time.GetUtcNow();
        IQueryable<AlertSilence> q = db.AlertSilences.AsNoTracking();
        if (!includeExpired) q = q.Where(s => s.EndsAt > now);
        return await q.OrderBy(s => s.StartsAt).Take(200).ToListAsync(ct);
    }

    public async Task<AlertSilence> CreateSilenceAsync(CreateSilenceInput input, string actor, CancellationToken ct)
    {
        DateTimeOffset now = time.GetUtcNow();
        var silence = new AlertSilence
        {
            Id = Ids.NewUlid(now),
            Workspace = string.IsNullOrWhiteSpace(input.Workspace) ? null : input.Workspace.Trim(),
            WorkflowIds = SerializeList(input.WorkflowIds),
            Entities = SerializeList(input.Entities),
            RuleNames = SerializeList(input.RuleNames),
            Severities = SerializeList(input.Severities),
            Comment = input.Comment.Trim(),
            StartsAt = input.StartsAt.ToUniversalTime(),
            EndsAt = input.EndsAt.ToUniversalTime(),
            CreatedBy = actor,
            CreatedAt = now,
        };
        db.AlertSilences.Add(silence);
        await db.SaveChangesAsync(ct);
        return silence;
    }

    public async Task<bool> DeleteSilenceAsync(string id, CancellationToken ct)
    {
        AlertSilence? row = await db.AlertSilences.FirstOrDefaultAsync(s => s.Id == id, ct);
        if (row is null) return false;
        db.AlertSilences.Remove(row);
        await db.SaveChangesAsync(ct);
        return true;
    }

    // ── Notification Channels ─────────────────────────────────────────────────

    public async Task<IReadOnlyList<NotificationChannel>> ListChannelsAsync(CancellationToken ct) =>
        await db.NotificationChannels.AsNoTracking().OrderBy(c => c.Name).ToListAsync(ct);

    public async Task<NotificationChannel> CreateChannelAsync(SaveChannelInput input, string actor, CancellationToken ct)
    {
        DateTimeOffset now = time.GetUtcNow();
        var ch = new NotificationChannel
        {
            Id = Ids.NewUlid(now),
            Name = input.Name.Trim(),
            Kind = input.Kind.Trim().ToLowerInvariant(),
            Enabled = input.Enabled,
            Config = (input.Config ?? new JsonObject()).ToJsonString(),
            ProtectedSecret = dispatcher.Protect(input.Secret),
            SecretHint = NotificationDispatcher.Hint(input.Secret),
            CreatedBy = actor,
            UpdatedAt = now,
        };
        db.NotificationChannels.Add(ch);
        await db.SaveChangesAsync(ct);
        return ch;
    }

    public async Task<NotificationChannel?> UpdateChannelAsync(string id, SaveChannelInput input, CancellationToken ct)
    {
        NotificationChannel? ch = await db.NotificationChannels.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (ch is null) return null;
        ch.Name = input.Name.Trim();
        ch.Kind = input.Kind.Trim().ToLowerInvariant();
        ch.Enabled = input.Enabled;
        ch.Config = (input.Config ?? new JsonObject()).ToJsonString();
        if (!string.IsNullOrWhiteSpace(input.Secret))
        {
            ch.ProtectedSecret = dispatcher.Protect(input.Secret);
            ch.SecretHint = NotificationDispatcher.Hint(input.Secret);
        }
        ch.UpdatedAt = time.GetUtcNow();
        await db.SaveChangesAsync(ct);
        return ch;
    }

    public async Task<bool> DeleteChannelAsync(string id, CancellationToken ct)
    {
        NotificationChannel? ch = await db.NotificationChannels.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (ch is null) return false;
        db.NotificationChannels.Remove(ch);
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<DispatchOutcome?> TestChannelAsync(string id, CancellationToken ct)
    {
        NotificationChannel? ch = await db.NotificationChannels.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, ct);
        if (ch is null) return null;
        return await dispatcher.SendTestAsync(ch, ct);
    }

    // ── Notification Routes ───────────────────────────────────────────────────

    public async Task<RoutesDocument> ListRoutesAsync(CancellationToken ct)
    {
        List<NotificationRoute> routes = await db.NotificationRoutes.AsNoTracking().OrderBy(r => r.SortOrder).ToListAsync(ct);
        int version = routes.Count > 0 ? routes.Max(r => r.Version) : 0;
        return new RoutesDocument(routes, version);
    }

    public async Task<RoutesDocument?> ReplaceRoutesAsync(string? ifMatch, IReadOnlyList<SaveRouteItem> items, CancellationToken ct)
    {
        List<NotificationRoute> existing = await db.NotificationRoutes.ToListAsync(ct);
        int currentVersion = existing.Count > 0 ? existing.Max(r => r.Version) : 0;
        string currentTag = $"\"r{currentVersion}\"";
        if (!string.IsNullOrWhiteSpace(ifMatch) && ifMatch.Trim() != currentTag) return null;

        db.NotificationRoutes.RemoveRange(existing);
        DateTimeOffset now = time.GetUtcNow();
        int nextVersion = currentVersion + 1;
        var created = new List<NotificationRoute>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            SaveRouteItem item = items[i];
            var r = new NotificationRoute
            {
                Id = !string.IsNullOrWhiteSpace(item.Id) && Ids.IsUlid(item.Id) ? item.Id : Ids.NewUlid(now),
                SortOrder = i,
                Name = item.Name.Trim(),
                Enabled = item.Enabled,
                Workspace = string.IsNullOrWhiteSpace(item.Workspace) ? null : item.Workspace.Trim(),
                WorkflowIds = SerializeList(item.WorkflowIds),
                Severities = SerializeList(item.Severities),
                ChannelIds = SerializeList(item.ChannelIds),
                AutoCreateIncident = item.AutoCreateIncident,
                AutoResolveIncident = item.AutoResolveIncident,
                RepeatIntervalMin = Math.Clamp(item.RepeatIntervalMin, 0, 10080),
                GroupWaitSec = Math.Clamp(item.GroupWaitSec, 0, 3600),
                Version = nextVersion,
                UpdatedAt = now,
            };
            created.Add(r);
            db.NotificationRoutes.Add(r);
        }
        await db.SaveChangesAsync(ct);
        return new RoutesDocument(created, nextVersion);
    }

    // ── Change & Deployment Events ────────────────────────────────────────────

    public async Task<IReadOnlyList<ChangeEvent>> ListChangeEventsAsync(
        string? workspace, DateTimeOffset? from, DateTimeOffset? to, string? workflowId, string? entity, string? kind, CancellationToken ct)
    {
        IQueryable<ChangeEvent> q = db.ChangeEvents.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(workspace)) q = q.Where(c => c.Workspace == workspace);
        if (from is { } f) q = q.Where(c => c.Ts >= f.ToUniversalTime());
        if (to is { } t) q = q.Where(c => c.Ts <= t.ToUniversalTime());
        if (!string.IsNullOrWhiteSpace(entity)) q = q.Where(c => c.Entity == entity);
        if (!string.IsNullOrWhiteSpace(kind)) q = q.Where(c => c.Kind == kind);
        List<ChangeEvent> rows = await q.OrderBy(c => c.Ts).Take(500).ToListAsync(ct);
        if (!string.IsNullOrWhiteSpace(workflowId))
        {
            rows = [.. rows.Where(c =>
            {
                IReadOnlyList<string> wfs = AlertStateMachine.ParseStringList(c.WorkflowIds);
                return wfs.Count == 0 || wfs.Contains(workflowId, StringComparer.OrdinalIgnoreCase);
            })];
        }
        return rows;
    }

    public async Task<ChangeEvent> CreateChangeEventAsync(CreateChangeEventInput input, string fallbackActor, CancellationToken ct)
    {
        DateTimeOffset now = time.GetUtcNow();
        var ev = new ChangeEvent
        {
            Id = Ids.NewUlid(now),
            Workspace = input.Workspace.Trim(),
            Ts = (input.Ts ?? now).ToUniversalTime(),
            Kind = input.Kind.Trim().ToLowerInvariant(),
            Title = input.Title.Trim(),
            Version = string.IsNullOrWhiteSpace(input.Version) ? null : input.Version.Trim(),
            Actor = string.IsNullOrWhiteSpace(input.Actor) ? fallbackActor : input.Actor.Trim(),
            Url = string.IsNullOrWhiteSpace(input.Url) ? null : input.Url.Trim(),
            WorkflowIds = SerializeList(input.WorkflowIds),
            Entity = string.IsNullOrWhiteSpace(input.Entity) ? null : input.Entity.Trim(),
            Metadata = input.Metadata?.ToJsonString(),
            CreatedAt = now,
        };
        db.ChangeEvents.Add(ev);
        await db.SaveChangesAsync(ct);
        return ev;
    }

    public async Task<bool> DeleteChangeEventAsync(string id, CancellationToken ct)
    {
        ChangeEvent? row = await db.ChangeEvents.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (row is null) return false;
        db.ChangeEvents.Remove(row);
        await db.SaveChangesAsync(ct);
        return true;
    }

    private static string SerializeList(IReadOnlyList<string>? values)
    {
        string[] clean = values is null ? [] : [.. values.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v.Trim()).Distinct(StringComparer.OrdinalIgnoreCase)];
        return JsonSerializer.Serialize(clean);
    }

    private static string? TrimNote(string? note)
    {
        if (string.IsNullOrWhiteSpace(note)) return null;
        string s = note.Trim();
        return s.Length > 500 ? s[..500] : s;
    }
}
