// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Collections.Frozen;
using System.Security.Claims;
using Fbmcp.Api.Core;
using Fbmcp.Auth;
using Fbmcp.Auth.Database;

namespace Fbmcp.Api.Hosting;

/// <summary>
/// The permission every call of <c>/api/v1</c> asks for, by its operation id. This is the only place that says who may
/// make a call: a call that is not listed is refused to everyone, and a test fails until it is listed.
/// <para>
/// A call that changes how the installation behaves from then on is for admins. One that acts on a single run, alert or
/// report is the daily work of operators.
/// </para>
/// </summary>
internal static class RoutePermissions
{
    /// <summary>
    /// What the portal needs to start, for everyone who may open it. Someone who was only invited to help with records that
    /// belong to another user has the portal's licence checked like anyone else, and reads nothing else here.
    /// </summary>
    private static readonly string[] Start = ["getDaphLicenseToken", KeepingPeriodEndpoints.Call];

    /// <summary>A copy of everything a user has. It needs a sign-in that is not long ago.</summary>
    private static readonly string[] Account = [OwnDataEndpoints.Call];

    /// <summary>The installation's data, the same for every signed-in user. Nothing in it is about a user.</summary>
    private static readonly string[] Data =
    [
        // What the data is about.
        "listWorkflows", "getWorkflow", "getDetectionSettings", "getPortalUploadStatus", "getOverview", "getReport", "queryAnalytics",
        "searchRows", "getRow", "getRowHistogram", "getRowSeries", "getRowAttrs", "getRowPatterns",
        "listSummaries", "getSummaryTotals", "listCategoryTotals", "getCategoryTotals",
        "listMeasureTotals", "getMeasureDistribution", "listMeasureChanges", "listMeasuresAsOf", "joinMeasures",
        "listRules", "getRuleTotals", "getRuleHistogram", "getRuleDurations", "getRuleResults",
        "getHomes", "getHomeTotals", "listHomePlaces", "getHomeAreas", "compareHome",
        // What the portal needs to start.
        "listLicenses", "checkTile", "listAssistantPrompts", "getAssistantPrompt", "listReportSchedules",
    ];

    /// <summary>The caller's own data only.</summary>
    private static readonly string[] Own =
    [
        "listDashboards", "createDashboard", "getDashboard", "updateDashboard", "deleteDashboard", "listDashboardShares", "storeDashboardShares",
        "listReportDocuments", "createReportDocument", "getReportDocument", "exportReportDocument", "updateReportDocument", "deleteReportDocument",
        "getWorkflowGroups", "storeWorkflowGroups", "getSavedFilters", "storeSavedFilters", "addAssistantFeedback", "recordUsage",
    ];

    /// <summary>How the installation runs.</summary>
    private static readonly string[] Operations =
    [
        "listAgents", "getAgent", "listWork", "getWork", "streamWork", "listRuns", "getRun", "listRunEvents", "streamRunEvents",
        "listWorkflowRevisions", "getWorkflowRevision", "diffWorkflowRevisions",
        // Models over any numbers the caller sends.
        "getMlStatus", "mlDetectAnomalies", "mlExplainAttribution", "mlPredictForecast", "mlPredictPace", "mlMinePrecursors", "mlClusterPatterns",
        "mlListModels", "mlGetModel", "mlScoreModel", "mlDriftModel",
        // Monitoring of the customer's own systems (Monitoring:Enabled).
        "listAlerts", "getAlertSummary", "getAlert", "streamAlerts", "listSilences", "listChangeEvents",
        "listMonitoringStatus", "getMonitoringStatus", "getMonitoringMetrics",
        "listTraceServices", "listTraces", "getTrace", "getTopology", "analyzeRootCause",
    ];

    /// <summary>The daily work.</summary>
    private static readonly string[] Work =
    [
        "createWork", "cancelWork", "retryWork", "uploadWorkflowFiles", "produceReport", "deliverReportDocument",
        "acknowledgeAlert", "resolveAlert", "createSilence", "deleteSilence", "createChangeEvent", "deleteChangeEvent",
        "ingestTraceSpans", "ingestOtlpTraces", "upsertTopologyEdge", "deleteTopologyEdge", "listHomePairs", "answerHomePair",
    ];

    private static readonly (string Permission, string[] Calls)[] Administration =
    [
        // The source's cursor may hold record ids.
        (Permissions.WorkflowsManage,
        [
            "storeWorkflowConfig", "deleteWorkflow", "getWorkflowSource", "resetWorkflowSourceCursor", "storeWorkflowThresholds", "previewRule",
            "getSandboxStatus", "runSandbox",
        ]),
        (Permissions.AgentsManage,
            ["createAgent", "disableAgent", "enableAgent", "setAgentWorkflows", "listCredentials", "createCredential", "revokeCredential"]),
        (Permissions.DetectionManage, ["storeDetectionSettings", "mlTrainModel", "mlDeleteModel"]),
        (Permissions.HygieneManage, ["getRetentionPolicies", "storeWorkflowRetention", "deleteWorkflowRetention"]),
        (Permissions.ReportsSchedule, ["storeReportSchedule"]),
        (Permissions.AlertingManage,
        [
            "listNotificationChannels", "createNotificationChannel", "updateNotificationChannel", "deleteNotificationChannel",
            "testNotificationChannel", "listNotificationRoutes", "replaceNotificationRoutes",
        ]),
        (Permissions.AiManage, ["storeAssistantPrompt", "listAssistantFeedback", "getAssistantBudget", "storeAssistantBudget"]),
        (Permissions.LicensesManage, ["putLicense", "getEntitlements"]),
        (Permissions.AuditRead, ["checkActivity", "listActivity", "listAuditChains", "listAuditEntries", "resolveAuditChain"]),
        (Permissions.UsageRead, ["getUsage"]),
    ];

    /// <summary>The permission of each operation. An operation named twice stops the start.</summary>
    public static readonly FrozenDictionary<string, string> ByOperation =
        Administration
            .Append((Permission: Permissions.RecordsUse, Calls: Start))
            .Append((Permission: Permissions.AccountManage, Calls: Account))
            .Append((Permission: Permissions.DataRead, Calls: Data))
            .Append((Permission: Permissions.OwnManage, Calls: Own))
            .Append((Permission: Permissions.OperationsRead, Calls: Operations))
            .Append((Permission: Permissions.OperationsManage, Calls: Work))
            .SelectMany(g => g.Calls.Select(id => (id, g.Permission)))
            .ToDictionary(x => x.id, x => x.Permission, StringComparer.Ordinal)
            .ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>Whether answers to this user leave out the staff's names and the installation's machines and files.</summary>
    public static bool HidesStaff(this AccessOptions access, ClaimsPrincipal user) => !access.May(user, Permissions.OperationsRead);

    /// <summary>Whether the user has <paramref name="permission"/>, for answers that differ by it.</summary>
    public static bool May(this AccessOptions access, ClaimsPrincipal user, string permission) => user.May(permission, access.SeparateUsers);
}
