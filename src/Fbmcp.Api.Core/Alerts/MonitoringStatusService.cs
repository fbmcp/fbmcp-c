// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fbmcp.Api.Core.Configs;
using Fbmcp.Api.Core.Search;
using Fbmcp.Api.Core.Settings;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.Core.Alerts;

internal sealed record MonitoringVerdictModel(string Tone, string Headline, string Summary);

internal sealed record MonitoringKpisModel(
    long Last24h,
    double UsualDay,
    double? DeltaPct,
    int ActiveWorkflows,
    int FiringCritical,
    int FiringWarning,
    int FiringInfo,
    int EntitiesTotal,
    int EntitiesCritical,
    int EntitiesElevated,
    int EntitiesQuiet);

internal sealed record MonitoringAttentionItem(
    string Kind,
    string Severity,
    string Title,
    string Detail,
    string? WorkflowId,
    string? Entity);

internal sealed record MonitoringEntityHealth(
    string Entity,
    string State,
    long Last24h,
    double UsualDay,
    double? Ratio);

internal sealed record MonitoringWorkspaceStatus(
    string Workspace,
    DateTimeOffset EvaluatedAt,
    MonitoringVerdictModel Verdict,
    MonitoringKpisModel Kpis,
    IReadOnlyList<MonitoringAttentionItem> Attention,
    IReadOnlyList<MonitoringEntityHealth> Entities);

/// <summary>
/// Server-side canonical evaluation of Monitoring workspace health (verdict, KPIs, attention signals, and entity states)
/// so headless callers, MCP tools, OEM UIs, and daph all observe the same calculation.
/// </summary>
internal sealed class MonitoringStatusService(
    FbmcpDbContext db,
    OverviewQueries overview,
    DetectionSettingsService detection,
    TimeProvider time)
{
    private const double QuietMinUsual = 200;
    private const double QuietShare = 0.1;

    public async Task<IReadOnlyList<MonitoringWorkspaceStatus>> ListAsync(Func<string, bool>? workspaceAllowed, CancellationToken ct)
    {
        DateTimeOffset now = time.GetUtcNow();
        IReadOnlyDictionary<string, double> defaults = await detection.EffectiveAsync(ct);
        Overview ov = await overview.LoadAsync(now, null, ct);

        Dictionary<string, (string Workspace, string Preset)> wfMeta = await LoadWorkflowWorkspacesAsync(ct);
        Dictionary<string, List<OverviewWorkflow>> byWorkspace = new(StringComparer.OrdinalIgnoreCase);

        foreach (OverviewWorkflow wf in ov.Workflows)
        {
            if (!wfMeta.TryGetValue(wf.Workflow, out (string Workspace, string Preset) meta) || meta.Preset != "monitoring")
            {
                continue;
            }
            if (workspaceAllowed is not null && !workspaceAllowed(meta.Workspace))
            {
                continue;
            }
            if (!byWorkspace.TryGetValue(meta.Workspace, out List<OverviewWorkflow>? list))
            {
                list = [];
                byWorkspace[meta.Workspace] = list;
            }
            list.Add(wf);
        }

        if (byWorkspace.Count == 0)
        {
            return [];
        }

        List<AlertInstance> activeAlerts = await db.AlertInstances.AsNoTracking()
            .Where(a => a.State == AlertStates.Firing || a.State == AlertStates.Acknowledged)
            .ToListAsync(ct);

        List<MonitoringWorkspaceStatus> results = [];
        foreach ((string workspace, List<OverviewWorkflow> wfs) in byWorkspace.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            List<AlertInstance> wsAlerts = [.. activeAlerts.Where(a => string.Equals(a.Workspace, workspace, StringComparison.OrdinalIgnoreCase))];
            results.Add(BuildWorkspaceStatus(workspace, now, ov.BaselineDays, defaults, wfs, wsAlerts));
        }
        return results;
    }

    public async Task<MonitoringWorkspaceStatus?> GetAsync(string workspace, CancellationToken ct)
    {
        IReadOnlyList<MonitoringWorkspaceStatus> all = await ListAsync(
            ws => string.Equals(ws, workspace, StringComparison.OrdinalIgnoreCase), ct);
        return all.Count > 0 ? all[0] : null;
    }

    internal static MonitoringWorkspaceStatus BuildWorkspaceStatus(
        string workspace,
        DateTimeOffset now,
        int baselineDays,
        IReadOnlyDictionary<string, double> defaults,
        IReadOnlyList<OverviewWorkflow> workflows,
        IReadOnlyList<AlertInstance> activeAlerts)
    {
        long total24h = 0;
        double totalUsual = 0;
        List<MonitoringAttentionItem> attention = [];
        Dictionary<string, (long Last24h, double Usual, double WorstRatio, bool Critical, bool Elevated)> entityAgg = new(StringComparer.OrdinalIgnoreCase);

        foreach (OverviewWorkflow wf in workflows)
        {
            IReadOnlyDictionary<string, double> th = MergeThresholds(defaults, wf.Thresholds);
            double wfUsual = wf.Days.Count > 0 ? wf.Days.Average(d => (double)d.Matched) : 0;
            total24h += wf.Last24h;
            totalUsual += wfUsual;

            double eventsRatio = th.GetValueOrDefault("eventsRatio", 2.0);
            double eventsMinExtra = th.GetValueOrDefault("eventsMinExtra", 100.0);
            if (wfUsual > 0 && wf.Last24h >= wfUsual * eventsRatio && (wf.Last24h - wfUsual) >= eventsMinExtra)
            {
                double ratio = wf.Last24h / wfUsual;
                string sev = ratio >= eventsRatio * 2 ? AlertSeverities.Critical : AlertSeverities.Warning;
                attention.Add(new MonitoringAttentionItem(
                    AlertKinds.EventsSpike,
                    sev,
                    string.Create(CultureInfo.InvariantCulture, $"{wf.Workflow}: {ratio:0.0}× usual volume"),
                    string.Create(CultureInfo.InvariantCulture, $"{wf.Last24h:N0} events in last 24h vs usual {wfUsual:N0}/day."),
                    wf.Workflow,
                    null));
            }

            double termRatio = th.GetValueOrDefault("terminalRatio", 4.0);
            double termMinExtra = th.GetValueOrDefault("terminalMinExtra", 200.0);
            Dictionary<string, double> termBase = wf.TerminalBaseline.ToDictionary(
                t => t.Terminal, t => baselineDays > 0 ? (double)t.Count / baselineDays : 0, StringComparer.OrdinalIgnoreCase);

            HashSet<string> allEntities = new(StringComparer.OrdinalIgnoreCase);
            foreach (OverviewTerminal t in wf.Terminals24h) allEntities.Add(t.Terminal);
            foreach (string t in termBase.Keys) allEntities.Add(t);
            Dictionary<string, long> term24h = wf.Terminals24h.ToDictionary(t => t.Terminal, t => t.Count, StringComparer.OrdinalIgnoreCase);

            foreach (string entity in allEntities)
            {
                long count = term24h.GetValueOrDefault(entity, 0);
                double usual = termBase.GetValueOrDefault(entity, 0);
                double ratio = usual > 0 ? count / usual : 0;
                bool isSpike = usual > 0 && count >= usual * termRatio && (count - usual) >= termMinExtra;
                bool isCrit = isSpike && ratio >= termRatio * 2;
                bool isElev = isSpike && !isCrit;

                if (isSpike)
                {
                    attention.Add(new MonitoringAttentionItem(
                        AlertKinds.EntitySpike,
                        isCrit ? AlertSeverities.Critical : AlertSeverities.Warning,
                        string.Create(CultureInfo.InvariantCulture, $"{entity}: {ratio:0.0}× usual in {wf.Workflow}"),
                        string.Create(CultureInfo.InvariantCulture, $"{count:N0} events in last 24h vs usual {usual:N0}/day."),
                        wf.Workflow,
                        entity));
                }

                if (entityAgg.TryGetValue(entity, out var prev))
                {
                    entityAgg[entity] = (
                        prev.Last24h + count,
                        prev.Usual + usual,
                        Math.Max(prev.WorstRatio, ratio),
                        prev.Critical || isCrit,
                        prev.Elevated || isElev);
                }
                else
                {
                    entityAgg[entity] = (count, usual, ratio, isCrit, isElev);
                }
            }
        }

        int firingCritical = 0;
        int firingWarning = 0;
        int firingInfo = 0;
        foreach (AlertInstance alert in activeAlerts)
        {
            if (alert.State == AlertStates.Firing)
            {
                if (alert.Severity == AlertSeverities.Critical) firingCritical++;
                else if (alert.Severity == AlertSeverities.Warning) firingWarning++;
                else firingInfo++;
            }
            attention.Add(new MonitoringAttentionItem(
                alert.Kind,
                alert.Severity,
                alert.Title,
                alert.Summary,
                alert.WorkflowId,
                alert.Entity));
        }

        List<MonitoringEntityHealth> entities = [];
        int entitiesCritical = 0;
        int entitiesElevated = 0;
        int entitiesQuiet = 0;
        foreach ((string entity, var agg) in entityAgg)
        {
            string state;
            if (agg.Critical) { state = "critical"; entitiesCritical++; }
            else if (agg.Elevated) { state = "elevated"; entitiesElevated++; }
            else if (agg.Usual >= QuietMinUsual && agg.Last24h <= agg.Usual * QuietShare) { state = "quiet"; entitiesQuiet++; }
            else { state = "healthy"; }

            double? ratio = agg.Usual > 0 ? Math.Round(agg.Last24h / agg.Usual, 2) : null;
            entities.Add(new MonitoringEntityHealth(entity, state, agg.Last24h, Math.Round(agg.Usual, 1), ratio));
        }

        entities = [.. entities
            .OrderBy(e => e.State switch { "critical" => 0, "elevated" => 1, "quiet" => 2, _ => 3 })
            .ThenByDescending(e => e.Last24h)
            .Take(200)];

        attention = [.. attention
            .OrderBy(a => a.Severity switch { AlertSeverities.Critical => 0, AlertSeverities.Warning => 1, _ => 2 })
            .ThenBy(a => a.Title, StringComparer.Ordinal)
            .Take(50)];

        double? deltaPct = totalUsual > 0 ? Math.Round(((total24h - totalUsual) / totalUsual) * 100.0, 1) : null;
        string tone;
        string headline;
        if (firingCritical > 0 || entitiesCritical > 0 || attention.Any(a => a.Severity == AlertSeverities.Critical))
        {
            tone = "bad";
            headline = string.Create(CultureInfo.InvariantCulture, $"{Math.Max(firingCritical, attention.Count(a => a.Severity == AlertSeverities.Critical))} critical issue(s) need attention");
        }
        else if (firingWarning > 0 || entitiesElevated > 0 || attention.Count > 0)
        {
            tone = "warn";
            headline = string.Create(CultureInfo.InvariantCulture, $"{attention.Count} item(s) need a look in the last 24 hours");
        }
        else
        {
            tone = "ok";
            headline = "Everything looks normal in the last 24 hours";
        }

        string summary = totalUsual > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{total24h:N0} events across {workflows.Count} workflow(s) vs usual {totalUsual:N0}/day ({deltaPct:+0.#;-0.#;0}%).")
            : string.Create(CultureInfo.InvariantCulture, $"{total24h:N0} events across {workflows.Count} workflow(s).");

        return new MonitoringWorkspaceStatus(
            workspace,
            now,
            new MonitoringVerdictModel(tone, headline, summary),
            new MonitoringKpisModel(
                total24h,
                Math.Round(totalUsual, 1),
                deltaPct,
                workflows.Count,
                firingCritical,
                firingWarning,
                firingInfo,
                entityAgg.Count,
                entitiesCritical,
                entitiesElevated,
                entitiesQuiet),
            attention,
            entities);
    }

    private async Task<Dictionary<string, (string Workspace, string Preset)>> LoadWorkflowWorkspacesAsync(CancellationToken ct)
    {
        var result = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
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
            string? title = root?["dataset"]?["dashboard"]?["title"]?.GetValue<string>();
            string workspace = string.IsNullOrWhiteSpace(title)
                ? "monitoring"
                : string.Join('-', title.Trim().ToLowerInvariant().Split([' ', '/', '_'], StringSplitOptions.RemoveEmptyEntries));
            result[w.Id] = (workspace, preset);
        }
        return result;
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

    internal static string FormatPrometheus(IReadOnlyList<MonitoringWorkspaceStatus> workspaces, int agentsOnline, int agentsOffline)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("# HELP fbmcp_monitoring_events_24h Total events ingested in the last 24 hours per monitoring workspace.");
        sb.AppendLine("# TYPE fbmcp_monitoring_events_24h gauge");
        foreach (MonitoringWorkspaceStatus ws in workspaces)
        {
            sb.Append(string.Create(CultureInfo.InvariantCulture, $"fbmcp_monitoring_events_24h{{workspace=\"{Esc(ws.Workspace)}\"}} {ws.Kpis.Last24h}\n"));
        }

        sb.AppendLine("# HELP fbmcp_monitoring_events_usual_day Baseline daily average events per monitoring workspace.");
        sb.AppendLine("# TYPE fbmcp_monitoring_events_usual_day gauge");
        foreach (MonitoringWorkspaceStatus ws in workspaces)
        {
            sb.Append(string.Create(CultureInfo.InvariantCulture, $"fbmcp_monitoring_events_usual_day{{workspace=\"{Esc(ws.Workspace)}\"}} {ws.Kpis.UsualDay}\n"));
        }

        sb.AppendLine("# HELP fbmcp_monitoring_alerts_firing Number of currently firing alerts by workspace and severity.");
        sb.AppendLine("# TYPE fbmcp_monitoring_alerts_firing gauge");
        foreach (MonitoringWorkspaceStatus ws in workspaces)
        {
            string w = Esc(ws.Workspace);
            sb.Append(string.Create(CultureInfo.InvariantCulture, $"fbmcp_monitoring_alerts_firing{{workspace=\"{w}\",severity=\"critical\"}} {ws.Kpis.FiringCritical}\n"));
            sb.Append(string.Create(CultureInfo.InvariantCulture, $"fbmcp_monitoring_alerts_firing{{workspace=\"{w}\",severity=\"warning\"}} {ws.Kpis.FiringWarning}\n"));
            sb.Append(string.Create(CultureInfo.InvariantCulture, $"fbmcp_monitoring_alerts_firing{{workspace=\"{w}\",severity=\"info\"}} {ws.Kpis.FiringInfo}\n"));
        }

        sb.AppendLine("# HELP fbmcp_monitoring_entities Number of monitored entities by workspace and health state.");
        sb.AppendLine("# TYPE fbmcp_monitoring_entities gauge");
        foreach (MonitoringWorkspaceStatus ws in workspaces)
        {
            string w = Esc(ws.Workspace);
            int healthy = Math.Max(0, ws.Kpis.EntitiesTotal - ws.Kpis.EntitiesCritical - ws.Kpis.EntitiesElevated - ws.Kpis.EntitiesQuiet);
            sb.Append(string.Create(CultureInfo.InvariantCulture, $"fbmcp_monitoring_entities{{workspace=\"{w}\",state=\"critical\"}} {ws.Kpis.EntitiesCritical}\n"));
            sb.Append(string.Create(CultureInfo.InvariantCulture, $"fbmcp_monitoring_entities{{workspace=\"{w}\",state=\"elevated\"}} {ws.Kpis.EntitiesElevated}\n"));
            sb.Append(string.Create(CultureInfo.InvariantCulture, $"fbmcp_monitoring_entities{{workspace=\"{w}\",state=\"quiet\"}} {ws.Kpis.EntitiesQuiet}\n"));
            sb.Append(string.Create(CultureInfo.InvariantCulture, $"fbmcp_monitoring_entities{{workspace=\"{w}\",state=\"healthy\"}} {healthy}\n"));
        }

        sb.AppendLine("# HELP fbmcp_agents_total Number of enabled fbmcp-w agents by online state.");
        sb.AppendLine("# TYPE fbmcp_agents_total gauge");
        sb.Append(string.Create(CultureInfo.InvariantCulture, $"fbmcp_agents_total{{state=\"online\"}} {agentsOnline}\n"));
        sb.Append(string.Create(CultureInfo.InvariantCulture, $"fbmcp_agents_total{{state=\"offline\"}} {agentsOffline}\n"));
        return sb.ToString();
    }

    private static string Esc(string v) => v.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
}
