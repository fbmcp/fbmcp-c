// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Auth.Database;

namespace Fbmcp.Api.Core;

/// <summary>
/// What the two accounts of the database may do. Dashboards, reports, filters, groups and what the portal notes about a
/// user are that user's rows, whatever a query asks for. The workflows and their results belong to the installation.
/// Agents, jobs and the calls about all users use the worker's account.
/// </summary>
internal static class DatabaseRules
{
    private const Rights ReadAdd = Rights.Read | Rights.Add, ReadChange = Rights.Read | Rights.Change;

    /// <param name="separateUsers"><see cref="AccessOptions.SeparateUsers"/>: nothing is shared between users.</param>
    public static RowRules For(bool separateUsers)
    {
        string shared = $"EXISTS (SELECT FROM public.dashboard_shares s WHERE s.dashboard_id = dashboards.id AND s.user_id = {RowRules.Me}";
        return new RowRules()
            .Owned("dashboards", sharedRead: separateUsers ? null : $"visibility = 'everyone' OR {shared})", sharedChange: separateUsers ? null : $"{shared} AND s.access = 'edit')")
            .Owned("dashboard_shares", sharedRead: separateUsers ? null : $"user_id = {RowRules.Me}")
            .Owned("workflow_groups")
            .Owned("saved_filters")
            // The automatic reports are about the installation's data and belong to nobody.
            .Owned("report_documents", sharedRead: separateUsers ? "cadence IS NOT NULL AND visibility = 'everyone'" : "visibility = 'everyone'")
            .Owned("assistant_feedback", "user_id", ReadAdd)
            // With more than reading, users could lower their own count.
            .Owned("assistant_usage", "user_id", Rights.Read)
            .Owned("assistant_reservations", "user_id", Rights.None)
            .Owned("usage_events", "user_id", ReadAdd)
            .Owned("portal_actions", "user_id", ReadAdd, ReadAdd | Rights.Remove)
            .Common("portal_action_chain", ReadChange)
            .Common("workflows", Rights.All)
            .Common("workflow_revisions", ReadAdd | Rights.Remove)
            .Common("workflow_retention_policies", Rights.All)
            .Common("agents", ReadAdd | Rights.Change)
            .Common("agent_credentials", ReadAdd | Rights.Change)
            .Common("work_items", Rights.All)
            .Common("source_cursors", ReadAdd | Rights.Change)
            .Common("audit_entries", Rights.Read, ReadAdd | Rights.Remove)
            .Common("audit_chains", ReadChange)
            .Common("licenses", ReadAdd | Rights.Change)
            .Common("license_state", Rights.Read)
            .Common("detection_settings", ReadAdd | Rights.Change)
            .Common("assistant_prompts", ReadAdd | Rights.Change)
            .Common("assistant_budget", Rights.None)
            .Common("report_schedules", ReadAdd | Rights.Change)
            .Common("alert_instances", ReadChange)
            .Common("alert_transitions", ReadAdd)
            .Common("alert_silences", Rights.All)
            .Common("notification_channels", Rights.All)
            .Common("notification_routes", Rights.All)
            .Common("notification_deliveries", ReadAdd)
            .Common("change_events", Rights.All)
            .Common("topology_edges", Rights.All)
            // A person's answer about two adverts puts the homes together again.
            .Common("home_listings", ReadChange)
            .Common("home_pairs", ReadAdd | Rights.Change)
            .Common("home_markets", ReadAdd | Rights.Change)
            .Common("trace_spans", ReadAdd)
            // What agents and jobs store. A user's request reads it only.
            .Common("runs", Rights.Read)
            .Common("run_events", Rights.Read)
            .Common("run_summaries", Rights.Read)
            .Common("run_categories", Rights.Read)
            .Common("run_measures", Rights.Read)
            .Common("run_subject_dims", Rights.Read)
            .Common("run_rule_summaries", Rights.Read)
            .Common("ingest_requests", Rights.Read)
            .Common("row_segments", Rights.Read)
            .Common("row_rollup_1m", Rights.Read)
            .Common("row_rollup_num_1m", Rights.Read)
            .Common("rule_rollup_1m", Rights.Read)
            .Common("row_history", Rights.Read)
            .Common("row_keys", Rights.Read)
            .Common("sources", Rights.Read)
            .Function("fbmcpc_forget_person(text)", user: false)
            .Function("fbmcpc_add_month(date)", user: false)
            .Function("fbmcpc_drop_month(date)", user: false)
            .Function("fbmcpc_analyze_rows()", user: false);
    }
}
