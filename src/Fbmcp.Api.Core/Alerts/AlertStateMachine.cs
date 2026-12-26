// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Fbmcp.Api.Data;

namespace Fbmcp.Api.Core.Alerts;

/// <summary>A single candidate alert signal produced by an evaluation pass.</summary>
internal sealed record AlertCandidate(
    string Workspace,
    string? WorkflowId,
    string Kind,
    string SignalKey,
    string? Entity,
    string Title,
    string Summary,
    string Severity,
    int ForDurationSec,
    int RecoverySec,
    string SnapshotJson)
{
    public string Fingerprint => AlertStateMachine.Fingerprint(Workspace, WorkflowId, SignalKey, Entity);
}

/// <summary>Outcome of evaluating one alert instance against the current pass.</summary>
internal sealed record AlertTransitionResult(
    bool Changed,
    string? FromState,
    string ToState,
    bool ShouldNotify,
    bool ShouldAutoIncident,
    bool ShouldAutoResolve);

/// <summary>Pure deterministic state machine, fingerprinting, silence matching, and route matching.</summary>
internal static class AlertStateMachine
{
    public static string Fingerprint(string workspace, string? workflowId, string signalKey, string? entity)
    {
        string raw = $"{workspace.Trim().ToLowerInvariant()}|{(workflowId ?? "").Trim().ToLowerInvariant()}|{signalKey.Trim().ToLowerInvariant()}|{(entity ?? "").Trim().ToLowerInvariant()}";
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexStringLower(hash);
    }

    /// <summary>
    /// Advances an existing alert instance when its condition is currently breached.
    /// Returns whether a state transition happened and whether notifications/auto-incidents should fire.
    /// </summary>
    public static AlertTransitionResult ApplyBreach(
        AlertInstance alert,
        AlertCandidate candidate,
        DateTimeOffset now,
        string? activeSilenceId,
        int repeatIntervalMin)
    {
        string prev = alert.State;
        alert.Title = candidate.Title;
        alert.Summary = candidate.Summary;
        alert.Severity = candidate.Severity;
        alert.Snapshot = candidate.SnapshotJson;
        alert.LastEvaluatedAt = now;
        alert.ClearSince = null;
        alert.SilencedBy = activeSilenceId;

        if (prev == AlertStates.Resolved)
        {
            alert.FirstSeenAt = now;
            alert.FiringSince = null;
            alert.AcknowledgedAt = null;
            alert.AcknowledgedBy = null;
            alert.ResolvedAt = null;
            alert.ResolvedBy = null;
            if (candidate.ForDurationSec <= 0)
            {
                alert.State = AlertStates.Firing;
                alert.FiringSince = now;
                alert.UpdatedAt = now;
                return new(true, prev, alert.State, activeSilenceId is null, activeSilenceId is null, false);
            }
            alert.State = AlertStates.Pending;
            alert.UpdatedAt = now;
            return new(true, prev, alert.State, false, false, false);
        }

        if (prev == AlertStates.Pending)
        {
            if ((now - alert.FirstSeenAt).TotalSeconds >= candidate.ForDurationSec)
            {
                alert.State = AlertStates.Firing;
                alert.FiringSince = now;
                alert.UpdatedAt = now;
                return new(true, prev, alert.State, activeSilenceId is null, activeSilenceId is null, false);
            }
            return new(false, prev, prev, false, false, false);
        }

        if (prev == AlertStates.Firing)
        {
            bool repeatDue = activeSilenceId is null
                && repeatIntervalMin > 0
                && (alert.LastNotifiedAt is null || (now - alert.LastNotifiedAt.Value).TotalMinutes >= repeatIntervalMin);
            return new(false, prev, prev, repeatDue, false, false);
        }

        // Acknowledged stays acknowledged while still breached.
        return new(false, prev, prev, false, false, false);
    }

    /// <summary>Advances an existing active alert when its condition is currently clear.</summary>
    public static AlertTransitionResult ApplyClear(
        AlertInstance alert,
        DateTimeOffset now,
        int recoverySec)
    {
        string prev = alert.State;
        alert.LastEvaluatedAt = now;

        if (prev == AlertStates.Resolved)
        {
            return new(false, prev, prev, false, false, false);
        }

        if (prev == AlertStates.Pending)
        {
            alert.State = AlertStates.Resolved;
            alert.ResolvedAt = now;
            alert.ResolvedBy = "system";
            alert.ClearSince = null;
            alert.UpdatedAt = now;
            return new(true, prev, alert.State, false, false, false);
        }

        alert.ClearSince ??= now;
        if ((now - alert.ClearSince.Value).TotalSeconds >= recoverySec)
        {
            alert.State = AlertStates.Resolved;
            alert.ResolvedAt = now;
            alert.ResolvedBy = "system";
            alert.ClearSince = null;
            alert.UpdatedAt = now;
            bool notify = alert.SilencedBy is null;
            return new(true, prev, alert.State, notify, false, alert.IncidentId is not null);
        }

        return new(false, prev, prev, false, false, false);
    }

    /// <summary>True when a silence window is active at <paramref name="now"/> and matches the alert.</summary>
    public static bool MatchesSilence(AlertSilence s, string workspace, string? workflowId, string? entity, string signalKey, string severity, DateTimeOffset now)
    {
        if (now < s.StartsAt || now >= s.EndsAt) return false;
        if (!string.IsNullOrWhiteSpace(s.Workspace) && !string.Equals(s.Workspace, workspace, StringComparison.OrdinalIgnoreCase)) return false;
        if (!MatchesList(s.WorkflowIds, workflowId)) return false;
        if (!MatchesList(s.Entities, entity)) return false;
        if (!MatchesList(s.RuleNames, signalKey)) return false;
        if (!MatchesList(s.Severities, severity)) return false;
        return true;
    }

    /// <summary>True when an enabled notification route matches the alert.</summary>
    public static bool MatchesRoute(NotificationRoute r, AlertInstance alert)
    {
        if (!r.Enabled) return false;
        if (!string.IsNullOrWhiteSpace(r.Workspace) && !string.Equals(r.Workspace, alert.Workspace, StringComparison.OrdinalIgnoreCase)) return false;
        if (!MatchesList(r.WorkflowIds, alert.WorkflowId)) return false;
        if (!MatchesList(r.Severities, alert.Severity)) return false;
        return true;
    }

    public static IReadOnlyList<string> ParseStringList(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return JsonSerializer.Deserialize<string[]>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static bool MatchesList(string json, string? value)
    {
        IReadOnlyList<string> list = ParseStringList(json);
        if (list.Count == 0) return true;
        if (string.IsNullOrWhiteSpace(value)) return false;
        return list.Any(x => string.Equals(x, value, StringComparison.OrdinalIgnoreCase));
    }
}
