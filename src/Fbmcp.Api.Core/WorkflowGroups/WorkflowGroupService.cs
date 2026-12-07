// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.Core.WorkflowGroups;

/// <summary>A named set of workflows, such as "Hardware errors". The portal's picker picks them all at once.</summary>
internal sealed record WorkflowGroup(string Name, IReadOnlyList<string> Workflows);

/// <summary>A user's groups as saved, and the version their ETag is made from.</summary>
internal sealed record WorkflowGroupsDocument(IReadOnlyList<WorkflowGroup> Groups, int Version)
{
    public string ETag => $"\"g{Version}\"";
}

/// <summary>
/// Each user's workflow groups (docs/features/workflow-groups.md): one list per user, read and replaced whole. They
/// are a label for the portal's view only. A group may name a workflow that no longer exists; the portal leaves it out.
/// </summary>
internal sealed class WorkflowGroupService(FbmcpDbContext db, TimeProvider time)
{
    public const int MaxGroups = 50;
    public const int MaxName = 40;

    /// <summary>The fewest and most workflows of a group: the same as a dashboard's workflow set, so a group always fits there.</summary>
    public const int MinWorkflows = 2;

    public const int MaxWorkflows = 20;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Checks the groups and returns them trimmed, with each group's ids once. Errors are keyed by field ("groups[1].name").</summary>
    public static List<WorkflowGroup> Check(IReadOnlyList<WorkflowGroup?>? groups, Dictionary<string, string[]> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        groups ??= [];
        var result = new List<WorkflowGroup>();
        if (groups.Count > MaxGroups)
        {
            errors["groups"] = [$"at most {MaxGroups} groups"];
            return result;
        }
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < groups.Count; i++)
        {
            string at = $"groups[{i}].";
            if (groups[i] is not { } g)
            {
                errors[$"groups[{i}]"] = ["a group with name and workflows"];
                continue;
            }
            string name = g.Name?.Trim() ?? "";
            if (name.Length is 0 or > MaxName)
            {
                errors[at + "name"] = [$"1-{MaxName} characters"];
            }
            else if (!names.Add(name))
            {
                errors[at + "name"] = ["used by another group"];
            }
            List<string> ids = [.. (g.Workflows ?? []).Distinct(StringComparer.Ordinal)];
            if (ids.Any(w => !Ids.IsWorkflowId(w)))
            {
                errors[at + "workflows"] = ["workflow ids: lowercase letters, digits, '_', '-'"];
            }
            else if (ids.Count is < MinWorkflows or > MaxWorkflows)
            {
                errors[at + "workflows"] = [$"{MinWorkflows}-{MaxWorkflows} workflows"];
            }
            result.Add(new WorkflowGroup(name, ids));
        }
        return result;
    }

    /// <summary>The user's groups; none (version 0) before the first save.</summary>
    public async Task<WorkflowGroupsDocument> GetAsync(string ownerId, CancellationToken ct)
    {
        WorkflowGroupList? row = await db.WorkflowGroups.AsNoTracking().FirstOrDefaultAsync(x => x.OwnerId == ownerId, ct);
        return row is null ? new WorkflowGroupsDocument([], 0) : From(row);
    }

    /// <summary>
    /// Replaces the user's groups. With <paramref name="ifMatch"/>, only when it is still the current ETag; otherwise
    /// null (stale). Two first saves at once: the second is stale too.
    /// </summary>
    public async Task<WorkflowGroupsDocument?> SaveAsync(string ownerId, string? ifMatch, IReadOnlyList<WorkflowGroup> groups, CancellationToken ct)
    {
        WorkflowGroupList? row = await db.WorkflowGroups.FirstOrDefaultAsync(x => x.OwnerId == ownerId, ct);
        string current = new WorkflowGroupsDocument([], row?.Version ?? 0).ETag;
        if (!string.IsNullOrWhiteSpace(ifMatch) && ifMatch.Trim() != current)
        {
            return null;
        }
        if (row is null)
        {
            row = new WorkflowGroupList { OwnerId = ownerId };
            db.WorkflowGroups.Add(row);
        }
        row.Groups = JsonSerializer.Serialize(groups, Json);
        row.Version++;
        row.UpdatedAt = time.GetUtcNow();
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            return null;
        }
        return From(row);
    }

    private static WorkflowGroupsDocument From(WorkflowGroupList row) =>
        new(JsonSerializer.Deserialize<List<WorkflowGroup>>(row.Groups, Json) ?? [], row.Version);
}
