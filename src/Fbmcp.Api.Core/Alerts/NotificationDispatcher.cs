// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Net.Http.Json;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fbmcp.Api.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;

namespace Fbmcp.Api.Core.Alerts;

internal sealed record DispatchOutcome(bool Ok, int LatencyMs, string? Error);

/// <summary>Dispatches alert notifications to Slack, Teams, PagerDuty, Opsgenie, Email, or signed Webhooks.</summary>
internal sealed class NotificationDispatcher(
    HttpClient http,
    IDataProtectionProvider protection,
    IOptions<AlertsOptions> options)
{
    internal const string SecretPurpose = "fbmcp-c.alerts.channel-secret.v1";
    private readonly IDataProtector _protector = protection.CreateProtector(SecretPurpose);

    public string? Protect(string? plaintext) =>
        string.IsNullOrWhiteSpace(plaintext) ? null : _protector.Protect(plaintext.Trim());

    public string? Unprotect(string? protectedValue)
    {
        if (string.IsNullOrWhiteSpace(protectedValue)) return null;
        try { return _protector.Unprotect(protectedValue); }
        catch (CryptographicException) { return null; }
    }

    public static string? Hint(string? plaintext)
    {
        if (string.IsNullOrWhiteSpace(plaintext)) return null;
        string s = plaintext.Trim();
        return s.Length <= 4 ? "••••" : "••••" + s[^4..];
    }

    public Task<DispatchOutcome> SendTestAsync(NotificationChannel channel, CancellationToken ct)
    {
        var sample = new AlertInstance
        {
            Id = "TEST0000000000000000000000",
            Fingerprint = "test",
            Workspace = "monitoring",
            Kind = AlertKinds.EventsSpike,
            SignalKey = "test-notification",
            Title = "Test alert from fbmcp-c",
            Summary = "This is a synthetic test notification to verify channel delivery.",
            Severity = AlertSeverities.Info,
            State = AlertStates.Firing,
            FirstSeenAt = DateTimeOffset.UtcNow,
            FiringSince = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        return SendAsync(channel, sample, ct);
    }

    public async Task<DispatchOutcome> SendAsync(NotificationChannel channel, AlertInstance alert, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            JsonObject cfg = ParseConfig(channel.Config);
            string? secret = Unprotect(channel.ProtectedSecret);
            string link = BuildAlertLink(options.Value, alert);

            switch (channel.Kind)
            {
                case NotificationChannelKinds.Slack:
                    await SendSlackAsync(secret ?? cfg["url"]?.GetValue<string>(), alert, link, ct);
                    break;
                case NotificationChannelKinds.Teams:
                    await SendTeamsAsync(secret ?? cfg["url"]?.GetValue<string>(), alert, link, ct);
                    break;
                case NotificationChannelKinds.PagerDuty:
                    await SendPagerDutyAsync(secret, alert, link, ct);
                    break;
                case NotificationChannelKinds.Opsgenie:
                    await SendOpsgenieAsync(secret, cfg["region"]?.GetValue<string>(), alert, ct);
                    break;
                case NotificationChannelKinds.Email:
                    await SendEmailAsync(cfg, secret, alert, link, ct);
                    break;
                case NotificationChannelKinds.Webhook:
                    await SendWebhookAsync(cfg["url"]?.GetValue<string>(), secret, alert, link, ct);
                    break;
                default:
                    return new(false, (int)sw.ElapsedMilliseconds, $"Unsupported channel kind '{channel.Kind}'.");
            }
            return new(true, (int)sw.ElapsedMilliseconds, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            string msg = ex.Message.Length > 480 ? ex.Message[..480] : ex.Message;
            return new(false, (int)sw.ElapsedMilliseconds, msg);
        }
    }

    /// <summary>Delivers a headless report summary to Slack, Teams, Email, or a signed Webhook.</summary>
    public async Task<DispatchOutcome> SendReportAsync(
        NotificationChannel channel, Guid reportId, string title, string markdown, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            JsonObject cfg = ParseConfig(channel.Config);
            string? secret = Unprotect(channel.ProtectedSecret);
            string link = string.IsNullOrWhiteSpace(options.Value.PortalBaseUrl)
                ? ""
                : $"{options.Value.PortalBaseUrl.TrimEnd('/')}/reports/{reportId}";
            string snippet = markdown.Length > 2800 ? markdown[..2800] + "\n…" : markdown;

            switch (channel.Kind)
            {
                case NotificationChannelKinds.Slack:
                    {
                        string? url = secret ?? cfg["url"]?.GetValue<string>();
                        if (string.IsNullOrWhiteSpace(url)) throw new InvalidOperationException("Slack webhook URL is missing.");
                        string text = $"*[REPORT]* {title}\n{snippet}" + (link.Length > 0 ? $"\n<{link}|Open report>" : "");
                        using HttpResponseMessage res = await http.PostAsJsonAsync(url, new { text }, ct);
                        res.EnsureSuccessStatusCode();
                        break;
                    }
                case NotificationChannelKinds.Teams:
                    {
                        string? url = secret ?? cfg["url"]?.GetValue<string>();
                        if (string.IsNullOrWhiteSpace(url)) throw new InvalidOperationException("Teams webhook URL is missing.");
                        var payload = new { title = $"[REPORT] {title}", text = snippet + (link.Length > 0 ? $"\n\n[Open report]({link})" : "") };
                        using HttpResponseMessage res = await http.PostAsJsonAsync(url, payload, ct);
                        res.EnsureSuccessStatusCode();
                        break;
                    }
                case NotificationChannelKinds.Email:
                    {
                        string host = cfg["host"]?.GetValue<string>() ?? "";
                        int port = cfg["port"]?.GetValue<int>() ?? 587;
                        string from = cfg["from"]?.GetValue<string>() ?? "";
                        string to = cfg["to"]?.GetValue<string>() ?? "";
                        string? username = cfg["username"]?.GetValue<string>();
                        bool ssl = cfg["ssl"]?.GetValue<bool>() ?? true;
                        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to))
                            throw new InvalidOperationException("Email channel requires host, from, and to.");
                        using var client = new SmtpClient(host, port) { EnableSsl = ssl };
                        if (!string.IsNullOrWhiteSpace(username))
                            client.Credentials = new System.Net.NetworkCredential(username, secret ?? "");
                        using var mail = new MailMessage(from, to)
                        {
                            Subject = $"[fbmcp report] {title}",
                            Body = markdown + (link.Length > 0 ? $"\nLink: {link}\n" : ""),
                        };
                        await client.SendMailAsync(mail, ct);
                        break;
                    }
                case NotificationChannelKinds.Webhook:
                    {
                        string? url = cfg["url"]?.GetValue<string>();
                        if (string.IsNullOrWhiteSpace(url)) throw new InvalidOperationException("Webhook URL is missing.");
                        string body = JsonSerializer.Serialize(new { eventType = "report.produced", reportId, title, markdown, link });
                        using var req = new HttpRequestMessage(HttpMethod.Post, url)
                        {
                            Content = new StringContent(body, Encoding.UTF8, "application/json"),
                        };
                        req.Headers.TryAddWithoutValidation("X-Fbmcp-Event", "report.produced");
                        if (!string.IsNullOrWhiteSpace(secret))
                        {
                            byte[] sig = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(body));
                            req.Headers.TryAddWithoutValidation("X-Fbmcp-Signature-256", "sha256=" + Convert.ToHexStringLower(sig));
                        }
                        using HttpResponseMessage res = await http.SendAsync(req, ct);
                        res.EnsureSuccessStatusCode();
                        break;
                    }
                default:
                    return new(false, (int)sw.ElapsedMilliseconds, $"Channel kind '{channel.Kind}' does not support report delivery.");
            }
            return new(true, (int)sw.ElapsedMilliseconds, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            string msg = ex.Message.Length > 480 ? ex.Message[..480] : ex.Message;
            return new(false, (int)sw.ElapsedMilliseconds, msg);
        }
    }

    private async Task SendSlackAsync(string? webhookUrl, AlertInstance alert, string link, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(webhookUrl)) throw new InvalidOperationException("Slack webhook URL is missing.");
        string tag = alert.State == AlertStates.Resolved ? "[RESOLVED]" : $"[{alert.Severity.ToUpperInvariant()}]";
        string text = $"{tag} {alert.Title}\n{alert.Summary}" + (link.Length > 0 ? $"\n<{link}|Open in portal>" : "");
        using HttpResponseMessage res = await http.PostAsJsonAsync(webhookUrl, new { text }, ct);
        res.EnsureSuccessStatusCode();
    }

    private async Task SendTeamsAsync(string? webhookUrl, AlertInstance alert, string link, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(webhookUrl)) throw new InvalidOperationException("Teams webhook URL is missing.");
        var payload = new
        {
            title = $"[{alert.Severity.ToUpperInvariant()}] {alert.Title}",
            text = alert.Summary + (link.Length > 0 ? $" — [Open in portal]({link})" : ""),
        };
        using HttpResponseMessage res = await http.PostAsJsonAsync(webhookUrl, payload, ct);
        res.EnsureSuccessStatusCode();
    }

    private async Task SendPagerDutyAsync(string? routingKey, AlertInstance alert, string link, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(routingKey)) throw new InvalidOperationException("PagerDuty routing key is missing.");
        string action = alert.State == AlertStates.Resolved ? "resolve" : "trigger";
        var payload = new
        {
            routing_key = routingKey,
            event_action = action,
            dedup_key = alert.Fingerprint,
            payload = new
            {
                summary = $"{alert.Title}: {alert.Summary}",
                source = alert.Entity ?? alert.WorkflowId ?? alert.Workspace,
                severity = alert.Severity is AlertSeverities.Critical or AlertSeverities.Warning or AlertSeverities.Info ? alert.Severity : "warning",
                custom_details = new { alert.Workspace, alert.WorkflowId, alert.Entity, alert.Kind, link },
            },
        };
        using HttpResponseMessage res = await http.PostAsJsonAsync("https://events.pagerduty.com/v2/enqueue", payload, ct);
        res.EnsureSuccessStatusCode();
    }

    private async Task SendOpsgenieAsync(string? apiKey, string? region, AlertInstance alert, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(apiKey)) throw new InvalidOperationException("Opsgenie API key is missing.");
        string host = string.Equals(region, "eu", StringComparison.OrdinalIgnoreCase) ? "https://api.eu.opsgenie.com" : "https://api.opsgenie.com";
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{host}/v2/alerts");
        req.Headers.TryAddWithoutValidation("Authorization", $"GenieKey {apiKey}");
        req.Content = JsonContent.Create(new
        {
            message = alert.Title,
            alias = alert.Fingerprint,
            description = alert.Summary,
            priority = alert.Severity == AlertSeverities.Critical ? "P1" : alert.Severity == AlertSeverities.Warning ? "P3" : "P5",
        });
        using HttpResponseMessage res = await http.SendAsync(req, ct);
        res.EnsureSuccessStatusCode();
    }

    private async Task SendWebhookAsync(string? url, string? hmacSecret, AlertInstance alert, string link, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(url)) throw new InvalidOperationException("Webhook URL is missing.");
        string body = JsonSerializer.Serialize(new
        {
            alert.Id,
            alert.Fingerprint,
            alert.Workspace,
            alert.WorkflowId,
            alert.Kind,
            alert.SignalKey,
            alert.Entity,
            alert.Title,
            alert.Summary,
            alert.Severity,
            alert.State,
            alert.FirstSeenAt,
            alert.FiringSince,
            alert.ResolvedAt,
            link,
        });
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        req.Headers.TryAddWithoutValidation("X-Fbmcp-Event", $"alert.{alert.State}");
        if (!string.IsNullOrWhiteSpace(hmacSecret))
        {
            byte[] sig = HMACSHA256.HashData(Encoding.UTF8.GetBytes(hmacSecret), Encoding.UTF8.GetBytes(body));
            req.Headers.TryAddWithoutValidation("X-Fbmcp-Signature-256", "sha256=" + Convert.ToHexStringLower(sig));
        }
        using HttpResponseMessage res = await http.SendAsync(req, ct);
        res.EnsureSuccessStatusCode();
    }

    private static async Task SendEmailAsync(JsonObject cfg, string? smtpPassword, AlertInstance alert, string link, CancellationToken ct)
    {
        string host = cfg["host"]?.GetValue<string>() ?? "";
        int port = cfg["port"]?.GetValue<int>() ?? 587;
        string from = cfg["from"]?.GetValue<string>() ?? "";
        string to = cfg["to"]?.GetValue<string>() ?? "";
        string? username = cfg["username"]?.GetValue<string>();
        bool ssl = cfg["ssl"]?.GetValue<bool>() ?? true;
        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to))
            throw new InvalidOperationException("Email channel requires host, from, and to.");

        using var client = new SmtpClient(host, port) { EnableSsl = ssl };
        if (!string.IsNullOrWhiteSpace(username))
            client.Credentials = new System.Net.NetworkCredential(username, smtpPassword ?? "");
        using var mail = new MailMessage(from, to)
        {
            Subject = $"[fbmcp {alert.Severity.ToUpperInvariant()}] {alert.Title}",
            Body = $"{alert.Summary}\n\nWorkspace: {alert.Workspace}\nState: {alert.State}\n" + (link.Length > 0 ? $"Link: {link}\n" : ""),
        };
        await client.SendMailAsync(mail, ct);
    }

    internal static string BuildAlertLink(AlertsOptions opts, AlertInstance alert)
    {
        if (!string.IsNullOrWhiteSpace(opts.AlertLinkTemplate))
        {
            return opts.AlertLinkTemplate.Trim()
                .Replace("{workspace}", Uri.EscapeDataString(alert.Workspace), StringComparison.Ordinal)
                .Replace("{alertId}", Uri.EscapeDataString(alert.Id), StringComparison.Ordinal)
                .Replace("{workflowId}", Uri.EscapeDataString(alert.WorkflowId ?? ""), StringComparison.Ordinal)
                .Replace("{entity}", Uri.EscapeDataString(alert.Entity ?? ""), StringComparison.Ordinal);
        }
        return string.IsNullOrWhiteSpace(opts.PortalBaseUrl)
            ? ""
            : $"{opts.PortalBaseUrl.TrimEnd('/')}/w/{Uri.EscapeDataString(alert.Workspace)}/alerts/{Uri.EscapeDataString(alert.Id)}";
    }

    private static JsonObject ParseConfig(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new JsonObject();
        try { return JsonNode.Parse(json) as JsonObject ?? new JsonObject(); }
        catch (JsonException) { return new JsonObject(); }
    }
}
