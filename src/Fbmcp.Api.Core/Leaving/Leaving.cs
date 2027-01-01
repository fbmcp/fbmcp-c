// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using Fbmcp.Api.Data;
using Fbmcp.Auth.Database;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.Core.Leaving;

/// <summary>
/// Removes what belongs to a person who deletes their account: boards, reports, groups, filters, ratings and visits. What
/// the installation has to remember, such as a changed setting or the tokens of a month, stays without the person.
/// </summary>
internal sealed class PortalLeaver(FbmcpDbContext db) : IForgetsPeople
{
    public async Task<string?> ForgetAsync(string userId, CancellationToken ct)
    {
        await db.Database.ExecuteSqlAsync($"SELECT fbmcpc_forget_person({userId})", ct);
        return null;
    }
}

/// <summary>What goes into the copy that users get of everything about them.</summary>
internal static class PortalOwnData
{
    private const string Installation = "It is about the installation, its workflows or their results, and nobody in particular.";

    public static OwnData<FbmcpDbContext> All { get; } = new OwnData<FbmcpDbContext>()
        .Table<Dashboard>("Boards", ["Version"])
        .Table<DashboardShare>("Boards you share")
        .Table<ReportDocument>("Reports", ["Version", "Cadence", "Workspace", "Workflows", "ProducedAt", "NoData", "NewerData", "AiState", "AiNote", "AiAttempts"])
        .Table<WorkflowGroupList>("Groups", ["Version"])
        .Table<SavedFilterList>("Saved filters", ["Version"])
        .Table<AssistantFeedback>("Ratings of the assistant's answers", owner: "UserId")
        .Table<AssistantUsage>("Use of the assistant", owner: "UserId")
        .Table<PortalAction>("What you changed", ["Seq", "Previous", "WhoSalt", "WhoHash", "DataSalt", "DataHash", "Seal"], owner: "UserId")
        .Table<UsageEvent>("Visits", owner: "UserId")
        .Without<AssistantReservation>("Tokens set aside while an answer is being written. What was used is in the copy.")
        .Without<WorkflowRevision>("The installation's settings. Who changed them is in the copy as what the user changed.")
        .Without<WorkItem>("The installation's work. Who asked for it is in the copy as what the user changed.")
        .Without<Workflow>(Installation).Without<WorkflowRetentionPolicy>(Installation).Without<DetectionSettingsRow>(Installation)
        .Without<Agent>(Installation).Without<AgentCredential>(Installation).Without<AuditEntryCopy>(Installation).Without<AuditChain>(Installation).Without<PortalActionChain>(Installation)
        .Without<Run>(Installation).Without<RunEvent>(Installation).Without<RunSummary>(Installation).Without<RunCategory>(Installation)
        .Without<RunMeasure>(Installation).Without<RunSubjectDim>(Installation).Without<RunRuleSummary>(Installation)
        .Without<IngestRequest>(Installation).Without<SourceCursor>(Installation)
        .Without<StoredLicense>(Installation).Without<LicenseClock>(Installation)
        .Without<AssistantPrompt>(Installation).Without<AssistantBudgetRow>(Installation).Without<ReportSchedule>(Installation)
        .Without<HomeListing>(Installation).Without<HomePair>(Installation).Without<HomeMarket>(Installation)
        .Without<AlertInstance>(Installation).Without<AlertTransition>(Installation).Without<AlertSilence>(Installation)
        .Without<NotificationChannel>(Installation).Without<NotificationRoute>(Installation).Without<NotificationDelivery>(Installation)
        .Without<ChangeEvent>(Installation).Without<TraceSpan>(Installation).Without<TopologyEdge>(Installation);

    /// <summary>The boards that others share with the user.</summary>
    public static async Task OfOthersAsync(FbmcpDbContext db, string user, OwnRows to)
    {
        var shared = db.DashboardShares.AsNoTracking().Where(s => s.UserId == user)
            .Join(db.Dashboards, s => s.DashboardId, d => d.Id, (s, d) => new { d.Title, s.Access, s.CreatedAt }).OrderBy(s => s.CreatedAt);
        await foreach (var s in shared.AsAsyncEnumerable().WithCancellation(to.Stop))
        {
            await to.AddAsync("Boards shared with you", new JsonObject { ["title"] = s.Title, ["access"] = s.Access, ["since"] = s.CreatedAt });
        }
    }
}
