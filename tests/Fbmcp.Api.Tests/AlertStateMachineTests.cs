// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Api.Core;
using Fbmcp.Api.Core.Alerts;
using Fbmcp.Api.Data;

namespace Fbmcp.Api.Tests;

public sealed class AlertStateMachineTests
{
    private static AlertCandidate SampleCandidate(int forSec = 120, int recSec = 60, string sev = AlertSeverities.Critical) =>
        new("ops", "pos-errors", AlertKinds.EventsSpike, "events_spike", "term-01",
            "Spike", "Events 3x usual", sev, forSec, recSec, "{}");

    [Fact]
    public void Fingerprint_is_deterministic_and_case_insensitive()
    {
        string a = AlertStateMachine.Fingerprint("Ops", "POS-Errors", "events_spike", "Term-01");
        string b = AlertStateMachine.Fingerprint("ops", "pos-errors", "events_spike", "term-01");
        Assert.Equal(a, b);
        Assert.Equal(64, a.Length);
    }

    [Fact]
    public void Pending_transitions_to_firing_after_forDuration()
    {
        DateTimeOffset t0 = new(2026, 12, 26, 10, 0, 0, TimeSpan.Zero);
        var alert = new AlertInstance
        {
            Id = "01J00000000000000000000001",
            State = AlertStates.Pending,
            FirstSeenAt = t0,
        };
        AlertCandidate c = SampleCandidate(forSec: 120);

        AlertTransitionResult early = AlertStateMachine.ApplyBreach(alert, c, t0.AddSeconds(60), null, 60);
        Assert.False(early.Changed);
        Assert.Equal(AlertStates.Pending, alert.State);

        AlertTransitionResult due = AlertStateMachine.ApplyBreach(alert, c, t0.AddSeconds(120), null, 60);
        Assert.True(due.Changed);
        Assert.Equal(AlertStates.Firing, alert.State);
        Assert.True(due.ShouldNotify);
        Assert.True(due.ShouldAutoIncident);
    }

    [Fact]
    public void Silenced_alert_transitions_to_firing_without_notifying()
    {
        DateTimeOffset t0 = new(2026, 12, 26, 10, 0, 0, TimeSpan.Zero);
        var alert = new AlertInstance { Id = "01J00000000000000000000002", State = AlertStates.Pending, FirstSeenAt = t0 };
        AlertTransitionResult res = AlertStateMachine.ApplyBreach(alert, SampleCandidate(forSec: 60), t0.AddSeconds(60), "SILENCE1", 60);

        Assert.True(res.Changed);
        Assert.Equal(AlertStates.Firing, alert.State);
        Assert.Equal("SILENCE1", alert.SilencedBy);
        Assert.False(res.ShouldNotify);
        Assert.False(res.ShouldAutoIncident);
    }

    [Fact]
    public void Firing_alert_resolves_after_recovery_window_and_triggers_auto_resolve()
    {
        DateTimeOffset t0 = new(2026, 12, 26, 10, 0, 0, TimeSpan.Zero);
        var alert = new AlertInstance
        {
            Id = "01J00000000000000000000003",
            State = AlertStates.Firing,
            IncidentId = "INC-1",
        };

        AlertTransitionResult first = AlertStateMachine.ApplyClear(alert, t0, recoverySec: 120);
        Assert.False(first.Changed);
        Assert.Equal(AlertStates.Firing, alert.State);

        AlertTransitionResult second = AlertStateMachine.ApplyClear(alert, t0.AddSeconds(120), recoverySec: 120);
        Assert.True(second.Changed);
        Assert.Equal(AlertStates.Resolved, alert.State);
        Assert.True(second.ShouldNotify);
        Assert.True(second.ShouldAutoResolve);
    }

    [Fact]
    public void Silence_matching_respects_window_and_filters()
    {
        DateTimeOffset t0 = new(2026, 12, 26, 10, 0, 0, TimeSpan.Zero);
        var silence = new AlertSilence
        {
            Workspace = "ops",
            WorkflowIds = "[\"pos-errors\"]",
            Entities = "[]",
            RuleNames = "[]",
            Severities = "[\"warning\"]",
            StartsAt = t0,
            EndsAt = t0.AddHours(1),
        };

        Assert.True(AlertStateMachine.MatchesSilence(silence, "ops", "pos-errors", "term-01", "events_spike", "warning", t0.AddMinutes(15)));
        Assert.False(AlertStateMachine.MatchesSilence(silence, "ops", "pos-errors", "term-01", "events_spike", "critical", t0.AddMinutes(15)));
        Assert.False(AlertStateMachine.MatchesSilence(silence, "ops", "pos-errors", "term-01", "events_spike", "warning", t0.AddHours(2)));
    }

    [Fact]
    public void Alert_link_builder_supports_headless_portal_and_oem_templates()
    {
        var alert = new AlertInstance
        {
            Id = "01J00000000000000000000009",
            Workspace = "payments ops",
            WorkflowId = "pos-errors",
            Entity = "term-01",
        };

        Assert.Equal("", NotificationDispatcher.BuildAlertLink(new AlertsOptions(), alert));

        Assert.Equal(
            "https://daph.example/w/payments%20ops/alerts/01J00000000000000000000009",
            NotificationDispatcher.BuildAlertLink(new AlertsOptions { PortalBaseUrl = "https://daph.example/" }, alert));

        Assert.Equal(
            "https://oem.example/ws/payments%20ops/wf/pos-errors/alert/01J00000000000000000000009?e=term-01",
            NotificationDispatcher.BuildAlertLink(new AlertsOptions
            {
                PortalBaseUrl = "https://daph.example",
                AlertLinkTemplate = "https://oem.example/ws/{workspace}/wf/{workflowId}/alert/{alertId}?e={entity}",
            }, alert));
    }
}
