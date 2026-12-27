// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Collections.Frozen;
using System.Security.Claims;
using Fbmcp.Api.Auth;
using Fbmcp.Api.Core;
using Fbmcp.Auth;
using Microsoft.AspNetCore.Authorization;

namespace Fbmcp.Api.Hosting;

/// <summary>Whose data a call of <c>/api/v1</c> answers with, or changes.</summary>
internal enum RouteAudience
{
    /// <summary>The installation's data, the same for every signed-in user. Nothing in it is about a user.</summary>
    Shared,

    /// <summary>The caller's own data only.</summary>
    Own,

    /// <summary>Other users, or how the installation works.</summary>
    Staff,
}

/// <summary>
/// The audience of every operator call, by its operation id (docs/features/separate-users.md). With
/// <c>Access:SeparateUsers</c> the staff calls need the operator role, on top of the role they always need. A call that
/// is not listed here counts as a staff call, and a test fails until it is listed.
/// </summary>
internal static class RouteAudiences
{
    private static readonly string[] Shared =
    [
        // What the data is about.
        "listWorkflows", "getWorkflow", "getDetectionSettings", "getPortalUploadStatus", "getOverview", "getReport", "queryAnalytics",
        "searchRows", "getRow", "getRowHistogram", "getRowSeries", "getRowAttrs", "getRowPatterns",
        "listSummaries", "getSummaryTotals", "listCategoryTotals", "getCategoryTotals",
        "listMeasureTotals", "getMeasureDistribution", "listMeasureChanges", "listMeasuresAsOf", "joinMeasures",
        "listRules", "getRuleTotals", "getRuleHistogram", "getRuleDurations", "getRuleResults",
        "getHomes", "getHomeTotals", "listHomePlaces", "getHomeAreas", "compareHome",
        // When it was last read. These leave out names, hosts and files for customers (HidesStaff).
        "listAgents", "getAgent", "listWork", "getWork", "streamWork", "listRuns", "getRun",
        // What the portal needs to start.
        "listLicenses", "getDaphLicenseToken", "checkTile", "listAssistantPrompts", "getAssistantPrompt", "listReportSchedules",
    ];

    private static readonly string[] Own =
    [
        "listDashboards", "createDashboard", "getDashboard", "updateDashboard", "deleteDashboard", "listDashboardShares", "storeDashboardShares",
        "listReportDocuments", "createReportDocument", "getReportDocument", "exportReportDocument", "updateReportDocument", "deleteReportDocument",
        "getWorkflowGroups", "storeWorkflowGroups", "getSavedFilters", "storeSavedFilters", "addAssistantFeedback", "recordUsage",
    ];

    private static readonly string[] Staff =
    [
        // Other users.
        "listActivity", "listAuditChains", "listAuditEntries", "resolveAuditChain", "getUsage", "listAssistantFeedback",
        // Workflows, and how their data gets in.
        "listWorkflowRevisions", "getWorkflowRevision", "diffWorkflowRevisions", "storeWorkflowConfig", "deleteWorkflow", "getWorkflowSource",
        "resetWorkflowSourceCursor", "storeWorkflowThresholds", "uploadWorkflowFiles", "previewRule",
        "createWork", "cancelWork", "retryWork", "listRunEvents", "streamRunEvents",
        "createAgent", "disableAgent", "enableAgent", "setAgentWorkflows", "listCredentials", "createCredential", "revokeCredential",
        "getSandboxStatus", "runSandbox", "listHomePairs", "answerHomePair",
        // Settings.
        "storeDetectionSettings", "getEntitlements", "putLicense", "storeAssistantPrompt", "storeReportSchedule", "produceReport", "deliverReportDocument",
        "getHygieneSettings", "storeHygieneSettings", "testHygieneRedaction", "getRetentionPolicies", "storeWorkflowRetention", "deleteWorkflowRetention",
        // Models over any numbers the caller sends.
        "getMlStatus", "mlDetectAnomalies", "mlExplainAttribution", "mlPredictForecast", "mlPredictPace", "mlMinePrecursors", "mlClusterPatterns",
        "mlListModels", "mlTrainModel", "mlGetModel", "mlDeleteModel", "mlScoreModel", "mlDriftModel",
        // Monitoring of the customer's own systems (Monitoring:Enabled).
        "listAlerts", "getAlertSummary", "getAlert", "acknowledgeAlert", "resolveAlert", "streamAlerts",
        "listSilences", "createSilence", "deleteSilence",
        "listNotificationChannels", "createNotificationChannel", "updateNotificationChannel", "deleteNotificationChannel", "testNotificationChannel",
        "listNotificationRoutes", "replaceNotificationRoutes",
        "listChangeEvents", "createChangeEvent", "deleteChangeEvent",
        "listMonitoringStatus", "getMonitoringStatus", "getMonitoringMetrics",
        "ingestTraceSpans", "ingestOtlpTraces", "listTraceServices", "listTraces", "getTrace",
        "getTopology", "upsertTopologyEdge", "deleteTopologyEdge", "analyzeRootCause",
    ];

    private static readonly FrozenDictionary<string, RouteAudience> ByOperation =
        Shared.Select(id => (id, RouteAudience.Shared))
            .Concat(Own.Select(id => (id, RouteAudience.Own)))
            .Concat(Staff.Select(id => (id, RouteAudience.Staff)))
            .ToFrozenDictionary(x => x.id, x => x.Item2, StringComparer.Ordinal);

    /// <summary>The audience of an operation; null when it is not listed.</summary>
    public static RouteAudience? Of(string operationId) => ByOperation.TryGetValue(operationId, out RouteAudience a) ? a : null;

    /// <summary>Asks for the operator role on every staff call of the group. Call it only with separate users.</summary>
    public static void KeepStaffCalls(RouteGroupBuilder api) => ((IEndpointConventionBuilder)api).Finally(b =>
    {
        string? id = b.Metadata.OfType<IEndpointNameMetadata>().LastOrDefault()?.EndpointName;
        if (id is null || Of(id) is null or RouteAudience.Staff)
        {
            b.Metadata.Add(new AuthorizeAttribute(Policies.Operator));
        }
    });

    /// <summary>Whether answers to this user leave out the staff's names and the installation's machines and files.</summary>
    public static bool HidesStaff(this AccessOptions access, ClaimsPrincipal user) =>
        access.SeparateUsers && !user.IsInRole(AuthRoles.Operator) && !user.IsInRole(AuthRoles.Admin);
}
