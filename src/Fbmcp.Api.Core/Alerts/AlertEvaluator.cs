// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fbmcp.Api.Core.Configs;
using Fbmcp.Api.Core.Ingest;
using Fbmcp.Api.Core.Search;
using Fbmcp.Api.Core.Settings;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Fbmcp.Api.Core.Alerts;

/// <summary>
/// Evaluates monitoring workflows, rules and agent health on the server, advancing AlertInstances through
/// AlertStateMachine, checking silences, dispatching notifications, and creating/resolving auto-incidents.
/// </summary>
internal sealed partial class AlertEvaluator(
    FbmcpDbContext db,
    OverviewQueries overview,
    DetectionSettingsService detection,
    NotificationDispatcher dispatcher,
    AutoIncidentClient incidents,
    IOptions<AlertsOptions> options,
    TimeProvider time,
    ILogger<AlertEvaluator> log)
{
    public async Task<int> EvaluateAsync(CancellationToken ct)
    {
        DateTimeOffset now = time.GetUtcNow();
        // Map workflowId -> (workspace slug, preset, rule alert configs).
        var workflowMeta = await LoadWorkflowMetaAsync(ct);
        if (!workflowMeta.Values.Any(m => m.Preset == "monitoring"))
        {
            return 0;
        }
        // Read only when there is something to watch: the overview counts every workflow's rows.
        IReadOnlyDictionary<string, double> defaults = await detection.EffectiveAsync(ct);
        Overview ov = await overview.LoadAsync(now, null, ct);
        var candidates = new List<AlertCandidate>();

        int defFor = Math.Max(0, options.Value.DefaultForDurationSeconds);
        int defRec = Math.Max(0, options.Value.DefaultRecoverySeconds);

        foreach (OverviewWorkflow wf in ov.Workflows)
        {
            if (!workflowMeta.TryGetValue(wf.Workflow, out WorkflowMeta? meta) || meta.Preset != "monitoring")
            {
                continue;
            }
            IReadOnlyDictionary<string, double> th = MergeThresholds(defaults, wf.Thresholds);
            double usual = wf.Days.Count > 0 ? wf.Days.Average(d => (double)d.Matched) : 0;

            // 1. Events spike
            double eventsRatio = th["eventsRatio"];
            double eventsMinExtra = th["eventsMinExtra"];
            if (usual > 0 && wf.Last24h >= usual * eventsRatio && (wf.Last24h - usual) >= eventsMinExtra)
            {
                double ratio = wf.Last24h / usual;
                OverviewTerminal? top = wf.Terminals24h.Count > 0 ? wf.Terminals24h[0] : null;
                string? dominant = top is not null && wf.Last24h > 0 && (double)top.Count / wf.Last24h >= th["terminalShare"] ? top.Terminal : null;
                string sev = ratio >= eventsRatio * 2 ? AlertSeverities.Critical : AlertSeverities.Warning;
                candidates.Add(new AlertCandidate(
                    meta.Workspace, wf.Workflow, AlertKinds.EventsSpike, "events_spike", dominant,
                    $"{wf.Workflow}: {ratio:0.0}× usual event volume",
                    $"Last 24h saw {wf.Last24h:N0} events vs usual {usual:N0}/day" + (dominant is not null ? $" (dominated by {dominant})." : "."),
                    sev, defFor, defRec,
                    JsonSerializer.Serialize(new { wf.Last24h, usual, ratio, dominant })));
            }

            // 2. Per-entity spike
            double termRatio = th["terminalRatio"];
            double termMinExtra = th["terminalMinExtra"];
            Dictionary<string, double> termBase = wf.TerminalBaseline.ToDictionary(
                t => t.Terminal, t => ov.BaselineDays > 0 ? (double)t.Count / ov.BaselineDays : 0, StringComparer.Ordinal);
            foreach (OverviewTerminal t in wf.Terminals24h)
            {
                double tu = termBase.GetValueOrDefault(t.Terminal, 0);
                if (tu > 0 && t.Count >= tu * termRatio && (t.Count - tu) >= termMinExtra)
                {
                    double ratio = t.Count / tu;
                    candidates.Add(new AlertCandidate(
                        meta.Workspace, wf.Workflow, AlertKinds.EntitySpike, "entity_spike", t.Terminal,
                        $"{t.Terminal}: {ratio:0.0}× usual events in {wf.Workflow}",
                        $"{t.Terminal} logged {t.Count:N0} events in 24h vs usual {tu:N0}/day.",
                        ratio >= termRatio * 2 ? AlertSeverities.Critical : AlertSeverities.Warning,
                        defFor, defRec,
                        JsonSerializer.Serialize(new { count = t.Count, usual = tu, ratio })));
                }
            }

            // 3. Rule problem & duration alerts
            double failRatio = th["failRatio"];
            double failMin = th["failMin"];
            double slowRatio = th["slowRatio"];
            double slowMin = th["slowMin"];
            foreach (OverviewRule r in wf.Rules)
            {
                meta.RuleAlerts.TryGetValue(r.Rule, out RuleAlertConfig? rcfg);
                if (rcfg is { Enabled: false }) continue;
                int rFor = rcfg?.ForDurationSec ?? defFor;
                int rRec = rcfg?.RecoverySec ?? defRec;
                string rSev = rcfg?.Severity ?? AlertSeverities.Warning;

                double dayShare = r.Last24h.Count > 0 ? (double)r.Last24h.Failures / r.Last24h.Count : 0;
                double baseShare = r.Baseline.Count > 0 ? (double)r.Baseline.Failures / r.Baseline.Count : 0;
                if (r.Last24h.Failures >= failMin && baseShare > 0 && dayShare >= baseShare * failRatio)
                {
                    double ratio = dayShare / baseShare;
                    candidates.Add(new AlertCandidate(
                        meta.Workspace, wf.Workflow, AlertKinds.RuleProblem, $"rule:{r.Rule}:problem", null,
                        $"{r.Rule}: {dayShare * 100:0.#}% problems ({ratio:0.0}× usual)",
                        $"{r.Last24h.Failures:N0} of {r.Last24h.Count:N0} cases had problems in the last 24h.",
                        rSev, rFor, rRec,
                        JsonSerializer.Serialize(new { rule = r.Rule, failures = r.Last24h.Failures, total = r.Last24h.Count, dayShare, baseShare, ratio })));
                }

                if (r.Last24h.Timed >= slowMin && r.Last24h.P95 is { } p95 && r.Baseline.P95 is { } baseP95 && baseP95 > 0 && p95 >= baseP95 * slowRatio)
                {
                    double ratio = (double)p95 / baseP95;
                    candidates.Add(new AlertCandidate(
                        meta.Workspace, wf.Workflow, AlertKinds.RuleDuration, $"rule:{r.Rule}:duration", null,
                        $"{r.Rule}: p95 latency {p95 / 1000.0:0.1}s ({ratio:0.0}× usual)",
                        $"Slowest 5% of cases took {p95 / 1000.0:0.1}s vs baseline {baseP95 / 1000.0:0.1}s.",
                        rSev, rFor, rRec,
                        JsonSerializer.Serialize(new { rule = r.Rule, p95, baseP95, ratio })));
                }
            }
        }

        // 4. Agent offline alerts (dead-man's-switch)
        double agentStaleMin = defaults["agentStaleMinutes"];
        DateTimeOffset staleCutoff = now.AddMinutes(-agentStaleMin);
        // The agent of the uploads in the portal runs only while there is one.
        List<Agent> offlineAgents = await db.Agents.AsNoTracking()
            .Where(a => !a.Disabled && a.Id != PortalIngestService.SystemAgentId && (a.LastSeenAt == null || a.LastSeenAt < staleCutoff))
            .ToListAsync(ct);
        string defaultWorkspace = workflowMeta.Values.FirstOrDefault(m => m.Preset == "monitoring")?.Workspace ?? "monitoring";
        foreach (Agent ag in offlineAgents)
        {
            candidates.Add(new AlertCandidate(
                defaultWorkspace, null, AlertKinds.AgentOffline, "agent_offline", ag.Id,
                $"Agent offline: {ag.DisplayName ?? ag.Id}",
                ag.LastSeenAt is { } seen
                    ? $"Agent {ag.Id} has not been seen since {seen:u} (threshold {agentStaleMin:0}m)."
                    : $"Agent {ag.Id} has never checked in.",
                AlertSeverities.Critical, 0, defRec,
                JsonSerializer.Serialize(new { agentId = ag.Id, ag.Host, lastSeenAt = ag.LastSeenAt })));
        }

        // Reconcile against active alerts in DB.
        List<AlertSilence> activeSilences = await db.AlertSilences.AsNoTracking()
            .Where(s => s.StartsAt <= now && s.EndsAt > now).ToListAsync(ct);
        List<NotificationRoute> routes = await db.NotificationRoutes.AsNoTracking()
            .Where(r => r.Enabled).OrderBy(r => r.SortOrder).ToListAsync(ct);
        Dictionary<string, NotificationChannel> channels = (await db.NotificationChannels.AsNoTracking()
            .Where(c => c.Enabled).ToListAsync(ct)).ToDictionary(c => c.Id, StringComparer.Ordinal);

        Dictionary<string, AlertCandidate> byFp = candidates.GroupBy(c => c.Fingerprint, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        List<AlertInstance> existing = await db.AlertInstances
            .Where(a => a.State != AlertStates.Resolved || byFp.Keys.Contains(a.Fingerprint))
            .ToListAsync(ct);
        Dictionary<string, AlertInstance> existingByFp = existing.ToDictionary(a => a.Fingerprint, StringComparer.Ordinal);

        int transitions = 0;

        // Apply breaches
        foreach (AlertCandidate c in byFp.Values)
        {
            string? silenceId = activeSilences
                .FirstOrDefault(s => AlertStateMachine.MatchesSilence(s, c.Workspace, c.WorkflowId, c.Entity, c.SignalKey, c.Severity, now))?.Id;

            if (!existingByFp.TryGetValue(c.Fingerprint, out AlertInstance? alert))
            {
                bool immediate = c.ForDurationSec <= 0;
                alert = new AlertInstance
                {
                    Id = Ids.NewUlid(now),
                    Fingerprint = c.Fingerprint,
                    Workspace = c.Workspace,
                    WorkflowId = c.WorkflowId,
                    Kind = c.Kind,
                    SignalKey = c.SignalKey,
                    Entity = c.Entity,
                    Title = c.Title,
                    Summary = c.Summary,
                    Severity = c.Severity,
                    State = immediate ? AlertStates.Firing : AlertStates.Pending,
                    FirstSeenAt = now,
                    FiringSince = immediate ? now : null,
                    LastEvaluatedAt = now,
                    SilencedBy = silenceId,
                    Snapshot = c.SnapshotJson,
                    UpdatedAt = now,
                };
                db.AlertInstances.Add(alert);
                db.AlertTransitions.Add(new AlertTransition
                {
                    AlertId = alert.Id,
                    FromState = null,
                    ToState = alert.State,
                    Actor = "system",
                    At = now,
                });
                transitions++;
                if (immediate && silenceId is null)
                {
                    await DispatchAndIncidentAsync(alert, routes, channels, createIncident: true, resolveIncident: false, now, ct);
                }
                continue;
            }

            List<NotificationRoute> matchedRoutes = [.. routes.Where(r => AlertStateMachine.MatchesRoute(r, alert))];
            int repeatMin = matchedRoutes.Count > 0 ? matchedRoutes.Min(r => r.RepeatIntervalMin) : 60;
            AlertTransitionResult res = AlertStateMachine.ApplyBreach(alert, c, now, silenceId, repeatMin);
            if (res.Changed)
            {
                transitions++;
                db.AlertTransitions.Add(new AlertTransition
                {
                    AlertId = alert.Id,
                    FromState = res.FromState,
                    ToState = res.ToState,
                    Actor = "system",
                    At = now,
                });
            }
            if (res.ShouldNotify || res.ShouldAutoIncident)
            {
                await DispatchAndIncidentAsync(alert, matchedRoutes, channels, res.ShouldAutoIncident, false, now, ct);
            }
        }

        // Apply clears for alerts no longer breached
        foreach (AlertInstance alert in existing)
        {
            if (byFp.ContainsKey(alert.Fingerprint) || alert.State == AlertStates.Resolved) continue;
            AlertTransitionResult res = AlertStateMachine.ApplyClear(alert, now, defRec);
            if (res.Changed)
            {
                transitions++;
                db.AlertTransitions.Add(new AlertTransition
                {
                    AlertId = alert.Id,
                    FromState = res.FromState,
                    ToState = res.ToState,
                    Actor = "system",
                    Note = "Condition recovered.",
                    At = now,
                });
                if (res.ShouldNotify || res.ShouldAutoResolve)
                {
                    List<NotificationRoute> matchedRoutes = [.. routes.Where(r => AlertStateMachine.MatchesRoute(r, alert))];
                    await DispatchAndIncidentAsync(alert, matchedRoutes, channels, false, res.ShouldAutoResolve, now, ct);
                }
            }
        }

        await db.SaveChangesAsync(ct);
        if (transitions > 0) LogEvaluated(log, transitions, byFp.Count);
        return transitions;
    }

    private async Task DispatchAndIncidentAsync(
        AlertInstance alert,
        IReadOnlyList<NotificationRoute> routes,
        Dictionary<string, NotificationChannel> channels,
        bool createIncident,
        bool resolveIncident,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var channelIds = routes
            .SelectMany(r => AlertStateMachine.ParseStringList(r.ChannelIds))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        foreach (string chId in channelIds)
        {
            if (!channels.TryGetValue(chId, out NotificationChannel? ch)) continue;
            DispatchOutcome outcome = await dispatcher.SendAsync(ch, alert, ct);
            db.NotificationDeliveries.Add(new NotificationDelivery
            {
                AlertId = alert.Id,
                ChannelId = ch.Id,
                ChannelName = ch.Name,
                ChannelKind = ch.Kind,
                Status = outcome.Ok ? "sent" : "failed",
                Error = outcome.Error,
                LatencyMs = outcome.LatencyMs,
                At = now,
            });
            if (outcome.Ok) alert.LastNotifiedAt = now;
        }

        if (createIncident && string.IsNullOrWhiteSpace(alert.IncidentId) && routes.Any(r => r.AutoCreateIncident))
        {
            AutoIncidentResult? inc = await incidents.CreateOrReuseAsync(alert, ct);
            if (inc is not null)
            {
                alert.IncidentId = inc.IncidentId;
                alert.IncidentKey = inc.Key;
            }
        }
        else if (resolveIncident && !string.IsNullOrWhiteSpace(alert.IncidentId) && routes.Any(r => r.AutoResolveIncident))
        {
            await incidents.ResolveAsync(alert.IncidentId, alert.Title, ct);
        }
    }

    private sealed record RuleAlertConfig(bool Enabled, string Severity, int ForDurationSec, int RecoverySec);
    private sealed record WorkflowMeta(string Workspace, string Preset, Dictionary<string, RuleAlertConfig> RuleAlerts);

    private async Task<Dictionary<string, WorkflowMeta>> LoadWorkflowMetaAsync(CancellationToken ct)
    {
        var result = new Dictionary<string, WorkflowMeta>(StringComparer.Ordinal);
        List<Workflow> workflows = await db.Workflows.AsNoTracking().Where(w => w.LatestRevision > 0).ToListAsync(ct);
        List<WorkflowRevision> revs = await db.WorkflowRevisions.AsNoTracking()
            .Where(r => workflows.Select(w => w.Id).Contains(r.WorkflowId))
            .ToListAsync(ct);
        Dictionary<(string, long), string> configByRev = revs.ToDictionary(r => (r.WorkflowId, r.Revision), r => r.Config);

        foreach (Workflow w in workflows)
        {
            string? cfgJson = configByRev.GetValueOrDefault((w.Id, w.LatestRevision));
            JsonObject? root = null;
            if (!string.IsNullOrWhiteSpace(cfgJson))
            {
                try { root = JsonNode.Parse(cfgJson) as JsonObject; }
                catch (JsonException) { }
            }
            string preset = Presets.Of(root, w.Id);
            string workspace = SlugOf(root) ?? "monitoring";
            var ruleAlerts = new Dictionary<string, RuleAlertConfig>(StringComparer.Ordinal);
            if (root?["rules"] is JsonArray rulesArr)
            {
                foreach (JsonNode? n in rulesArr)
                {
                    if (n is not JsonObject ro) continue;
                    string? name = ro["name"]?.GetValue<string>();
                    if (string.IsNullOrWhiteSpace(name) || ro["alert"] is not JsonObject ao) continue;
                    bool enabled = ao["enabled"]?.GetValue<bool>() ?? true;
                    string sev = ao["severity"]?.GetValue<string>() ?? AlertSeverities.Warning;
                    int forSec = ao["forDurationSec"]?.GetValue<int>() ?? options.Value.DefaultForDurationSeconds;
                    int recSec = ao["recoverySec"]?.GetValue<int>() ?? options.Value.DefaultRecoverySeconds;
                    ruleAlerts[name] = new RuleAlertConfig(enabled, sev, forSec, recSec);
                }
            }
            result[w.Id] = new WorkflowMeta(workspace, preset, ruleAlerts);
        }
        return result;
    }

    private static string? SlugOf(JsonObject? root)
    {
        string? title = root?["dataset"]?["dashboard"]?["title"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(title)) return null;
        return string.Join('-', title.Trim().ToLowerInvariant().Split([' ', '/', '_'], StringSplitOptions.RemoveEmptyEntries));
    }

    private static IReadOnlyDictionary<string, double> MergeThresholds(IReadOnlyDictionary<string, double> defaults, string? workflowJson)
    {
        if (string.IsNullOrWhiteSpace(workflowJson)) return defaults;
        var merged = new Dictionary<string, double>(defaults, StringComparer.Ordinal);
        try
        {
            if (JsonNode.Parse(workflowJson) is JsonObject o)
            {
                foreach ((string k, JsonNode? v) in o)
                {
                    if (v is JsonValue jv && jv.TryGetValue(out double d) && double.IsFinite(d)) merged[k] = d;
                }
            }
        }
        catch (JsonException) { }
        return merged;
    }

    [LoggerMessage(LogLevel.Information, "Alert evaluation completed: {Transitions} transitions across {Candidates} breached candidates.")]
    private static partial void LogEvaluated(ILogger log, int transitions, int candidates);
}
