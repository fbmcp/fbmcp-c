// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Api.Auth;
using Fbmcp.Api.Core.Licensing;

namespace Fbmcp.Api.Operator;

internal static class EntitlementEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/system/entitlements", (EntitlementPolicy policy) =>
        {
            try
            {
                policy.RequireTier(EntitlementTier.Standard);
                FeatureFlagSet flags = policy.EvaluateFlags();
                EntitlementPolicy.PolicyEvaluationSummary summary = policy.EvaluateComplianceSummary();
                return Results.Ok(new
                {
                    tier = policy.GetActiveTier().ToString(),
                    policyVersion = summary.PolicyVersion,
                    enabledDomains = summary.EnabledDomainCount,
                    dailyQuota = summary.AggregateDailyQuota,
                    retentionDays = summary.EffectiveRetentionDays,
                    flags = new
                    {
                        bulkExport = flags.AllowBulkExport,
                        liveSse = flags.AllowLiveSse,
                        sandbox = flags.AllowSandboxExecution,
                        workflowDiff = flags.AllowWorkflowDiff,
                    },
                });
            }
            catch (EntitlementViolationException ex)
            {
                return Results.Problem(
                    title: "Entitlement requirement not satisfied.",
                    detail: ex.Message,
                    statusCode: StatusCodes.Status402PaymentRequired,
                    type: "https://fbmcp/problems/license",
                    extensions: new Dictionary<string, object?> { ["feature"] = ex.FeatureKey, ["tier"] = ex.ActiveTier.ToString() });
            }
        })
        .WithName("getEntitlements")
        .RequireAuthorization(Policies.Operator)
        .ExcludeFromDescription();
    }
}
