// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Fbmcp.Api.Hosting;

namespace Fbmcp.Api.IntegrationTests;

/// <summary>
/// Every call of /api/v1, made by every role. What each role may do is written out here and not read from the list the
/// API uses, so a change of that list has to be made twice.
/// </summary>
public class PermissionTests(ApiFactory together, SeparateUsersApi separate) : IClassFixture<ApiFactory>, IClassFixture<SeparateUsersApi>
{
    /// <summary>The calls that change something, or take a body, and are open to every user with a role.</summary>
    private static readonly string[] EveryoneChanges =
    [
        "createDashboard", "updateDashboard", "deleteDashboard", "storeDashboardShares",
        "createReportDocument", "updateReportDocument", "deleteReportDocument",
        "storeWorkflowGroups", "storeSavedFilters", "addAssistantFeedback", "recordUsage",
        "checkTile", "queryAnalytics", "joinMeasures", "compareHome",
    ];

    /// <summary>Someone who was only invited to help with records of another user: the portal checks its licence for them too, and they have an account.</summary>
    private static readonly string[] Members = ["getDaphLicenseToken", "listKeepingPeriods", "getOwnData"];

    /// <summary>Calls with a body that compute something and store nothing: a viewer among colleagues has them, a customer has not.</summary>
    private static readonly string[] ColleaguesCompute =
    [
        "mlDetectAnomalies", "mlExplainAttribution", "mlPredictForecast", "mlPredictPace", "mlMinePrecursors", "mlClusterPatterns",
        "mlScoreModel", "mlDriftModel",
    ];

    private static readonly string[] OperatorChanges =
    [
        "createWork", "cancelWork", "retryWork", "uploadWorkflowFiles", "produceReport", "deliverReportDocument",
        "acknowledgeAlert", "resolveAlert", "createSilence", "deleteSilence", "createChangeEvent", "deleteChangeEvent",
        "ingestTraceSpans", "ingestOtlpTraces", "upsertTopologyEdge", "deleteTopologyEdge", "answerHomePair",
    ];

    /// <summary>What a customer does not read, and a viewer among colleagues does.</summary>
    private static readonly string[] ColleaguesRead =
    [
        "listAgents", "getAgent", "listWork", "getWork", "streamWork", "listRuns", "getRun", "listRunEvents", "streamRunEvents",
        "listWorkflowRevisions", "getWorkflowRevision", "diffWorkflowRevisions",
        "getMlStatus", "mlListModels", "mlGetModel", "listAlerts", "getAlertSummary", "getAlert", "streamAlerts", "listSilences", "listChangeEvents",
        "listMonitoringStatus", "getMonitoringStatus", "getMonitoringMetrics",
        "listTraceServices", "listTraces", "getTrace", "getTopology", "analyzeRootCause",
    ];

    private static readonly string[] OperatorReads = ["listHomePairs"];

    private static readonly string[] AdminReads =
    [
        "getWorkflowSource", "getSandboxStatus", "listCredentials", "getRetentionPolicies",
        "listNotificationChannels", "listNotificationRoutes", "listAssistantFeedback", "getAssistantBudget", "getEntitlements",
        "checkActivity", "listActivity", "listAuditChains", "listAuditEntries", "getUsage",
    ];

    private static bool Allowed(string id, string method, string role, bool separateUsers)
    {
        bool staff = role is "operator" or "admin";
        bool colleague = staff || (role == "viewer" && !separateUsers);
        if (role == "none") return false;
        if (role == "admin") return true;
        if (Members.Contains(id)) return true;
        if (role == "member") return false;
        return method == "GET"
            ? !AdminReads.Contains(id) && (staff || !OperatorReads.Contains(id)) && (colleague || !ColleaguesRead.Contains(id))
            : EveryoneChanges.Contains(id) || (colleague && ColleaguesCompute.Contains(id)) || (staff && OperatorChanges.Contains(id));
    }

    [Fact]
    public void Every_call_is_on_the_list_and_nothing_else_is()
    {
        List<(string? Id, string Method, string Path)> routes = Routes.Of(together);
        Assert.True(routes.Count > 100, $"{routes.Count} calls");
        Assert.Equal([], routes.Where(r => r.Id is null).Select(r => $"{r.Method} {r.Path}"));
        Assert.Equal([], routes.Where(r => !RoutePermissions.ByOperation.ContainsKey(r.Id!)).Select(r => $"{r.Method} {r.Path} {r.Id}"));
        Assert.Equal([], RoutePermissions.ByOperation.Keys.Except(routes.Select(r => r.Id!)));
        Assert.Equal([], EveryoneChanges.Concat(ColleaguesCompute).Concat(OperatorChanges).Concat(ColleaguesRead).Concat(OperatorReads).Concat(AdminReads)
            .Except(routes.Select(r => r.Id!)));
    }

    [Theory]
    [InlineData("anonymous")]
    [InlineData("none")]
    [InlineData("member")]
    [InlineData("viewer")]
    [InlineData("operator")]
    [InlineData("admin")]
    public async Task Each_role_makes_its_own_calls_and_is_refused_on_all_others(string role)
    {
        foreach (bool separateUsers in new[] { false, true })
        {
            ApiFactory api = separateUsers ? separate : together;
            using HttpClient c = api.CreateClient();
            if (role != "anonymous")
            {
                c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                    "Bearer", ApiFactory.PortalToken(role == "none" ? [] : [role], $"{role}-{separateUsers}"));
            }
            var wrong = new ConcurrentBag<string>();
            await Parallel.ForEachAsync(Routes.Of(api), new ParallelOptions { MaxDegreeOfParallelism = 8 }, async (route, _) =>
            {
                HttpStatusCode? status = await Status(c, route.Id!, route.Method, route.Path);
                bool good = role == "anonymous"
                    ? status == HttpStatusCode.Unauthorized
                    : Allowed(route.Id!, route.Method, role, separateUsers) == (status is not (HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized));
                if (!good) wrong.Add($"{route.Id} separate={separateUsers}: {status}");
            });
            Assert.Equal([], wrong.Order());
        }
    }

    /// <summary>The status of one call; null for a live stream that is open and has nothing to say yet.</summary>
    private static async Task<HttpStatusCode?> Status(HttpClient c, string id, string method, string path)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        // A form call answers 415 to JSON before it looks at the role.
        if (id is "uploadWorkflowFiles" or "runSandbox") request.Content = new MultipartFormDataContent { { new StringContent("x"), "x" } };
        else if (method is "POST" or "PUT") request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        using var wait = new CancellationTokenSource(id.StartsWith("stream", StringComparison.Ordinal) ? TimeSpan.FromSeconds(3) : TimeSpan.FromSeconds(60));
        try
        {
            using HttpResponseMessage r = await c.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, wait.Token);
            return r.StatusCode;
        }
        catch (OperationCanceledException) when (id.StartsWith("stream", StringComparison.Ordinal))
        {
            return null;
        }
    }

    [Fact]
    public async Task Configuration_is_refused_to_an_operator_and_open_to_an_admin()
    {
        await Helpers.CreateWorkflow(together, "perm");
        using HttpClient op = together.PortalClient("operator");
        using HttpClient admin = together.PortalClient("admin");
        foreach (string path in new[] { "settings/retention", "activity", "sandbox/status" })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await op.GetAsync("/api/v1/" + path)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/v1/" + path)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await op.DeleteAsync("/api/v1/workflows/perm")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await op.GetAsync("/api/v1/workflows/perm")).StatusCode);
        Assert.True((await admin.DeleteAsync("/api/v1/workflows/perm")).IsSuccessStatusCode);
    }
}
