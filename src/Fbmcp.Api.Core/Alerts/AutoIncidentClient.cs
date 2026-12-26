// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Fbmcp.Api.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Fbmcp.Api.Core.Alerts;

internal sealed record AutoIncidentResult(string IncidentId, string Key);

/// <summary>Calls fbmcp-crud's monitoring incidents API to auto-create and auto-resolve incidents from firing alerts.</summary>
internal sealed partial class AutoIncidentClient(
    HttpClient http,
    IOptions<AlertsOptions> options,
    ILogger<AutoIncidentClient> log)
{
    public bool Configured => !string.IsNullOrWhiteSpace(options.Value.IncidentsBaseUrl);

    public async Task<AutoIncidentResult?> CreateOrReuseAsync(AlertInstance alert, CancellationToken ct)
    {
        if (!Configured) return null;
        string url = $"{options.Value.IncidentsBaseUrl.TrimEnd('/')}/api/v1/incidents";
        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        ApplyAuth(req);
        req.Content = JsonContent.Create(new
        {
            workspaceSlug = alert.Workspace,
            title = alert.Title,
            description = alert.Summary,
            severity = alert.Severity == AlertSeverities.Critical ? "critical" : alert.Severity == AlertSeverities.Warning ? "high" : "medium",
            alertFingerprint = alert.Fingerprint,
            autoCreated = true,
            evidence = new[]
            {
                new
                {
                    kind = alert.Kind == AlertKinds.MlAnomaly ? "ml_anomaly" : alert.Kind is AlertKinds.RuleProblem or AlertKinds.RuleDuration ? "rule" : "attention_signal",
                    workflowId = alert.WorkflowId,
                    entity = alert.Entity,
                    summary = alert.Summary,
                },
            },
        });
        try
        {
            using HttpResponseMessage res = await http.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode)
            {
                LogAutoCreateFailed(log, alert.Id, (int)res.StatusCode);
                return null;
            }
            JsonObject? body = await res.Content.ReadFromJsonAsync<JsonObject>(ct);
            string? id = body?["id"]?.GetValue<string>();
            string? key = body?["key"]?.GetValue<string>();
            return string.IsNullOrWhiteSpace(id) ? null : new AutoIncidentResult(id, key ?? id);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogAutoIncidentError(log, alert.Id, ex);
            return null;
        }
    }

    public async Task ResolveAsync(string incidentId, string alertTitle, CancellationToken ct)
    {
        if (!Configured || string.IsNullOrWhiteSpace(incidentId)) return;
        string url = $"{options.Value.IncidentsBaseUrl.TrimEnd('/')}/api/v1/incidents/{Uri.EscapeDataString(incidentId)}";
        try
        {
            using var getReq = new HttpRequestMessage(HttpMethod.Get, url);
            ApplyAuth(getReq);
            using HttpResponseMessage getRes = await http.SendAsync(getReq, ct);
            if (!getRes.IsSuccessStatusCode) return;
            JsonObject? current = await getRes.Content.ReadFromJsonAsync<JsonObject>(ct);
            int version = current?["version"]?.GetValue<int>() ?? 1;

            using var req = new HttpRequestMessage(HttpMethod.Patch, url);
            ApplyAuth(req);
            req.Content = JsonContent.Create(new { version, status = "resolved" });
            using HttpResponseMessage res = await http.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode) LogAutoResolveFailed(log, incidentId, (int)res.StatusCode);

            using var commentReq = new HttpRequestMessage(HttpMethod.Post, $"{url}/comments");
            ApplyAuth(commentReq);
            commentReq.Content = JsonContent.Create(new { body = $"Auto-resolved after alert '{alertTitle}' recovered." });
            await http.SendAsync(commentReq, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogAutoIncidentError(log, incidentId, ex);
        }
    }

    private void ApplyAuth(HttpRequestMessage req)
    {
        if (!string.IsNullOrWhiteSpace(options.Value.IncidentsSecret))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.Value.IncidentsSecret);
        }
    }

    [LoggerMessage(LogLevel.Warning, "Auto-incident creation for alert {AlertId} returned HTTP {StatusCode}.")]
    private static partial void LogAutoCreateFailed(ILogger log, string alertId, int statusCode);

    [LoggerMessage(LogLevel.Warning, "Auto-incident resolution for incident {IncidentId} returned HTTP {StatusCode}.")]
    private static partial void LogAutoResolveFailed(ILogger log, string incidentId, int statusCode);

    [LoggerMessage(LogLevel.Error, "Auto-incident call failed for {TargetId}.")]
    private static partial void LogAutoIncidentError(ILogger log, string targetId, Exception ex);
}
