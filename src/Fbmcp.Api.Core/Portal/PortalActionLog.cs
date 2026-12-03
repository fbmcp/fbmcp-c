// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using Fbmcp.Api.Data;

namespace Fbmcp.Api.Core.Portal;

/// <summary>The portal user behind a request (Keycloak sub and preferred_username).</summary>
internal sealed record PortalUser(string Id, string Name);

/// <summary>Records what portal users changed (docs/database.md, portal_actions). Never tokens or `sets` values.</summary>
internal sealed class PortalActionLog(FbmcpDbContext db, TimeProvider time)
{
    public async Task RecordAsync(PortalUser user, string action, string targetType, string targetId, JsonObject? data, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(user);
        db.PortalActions.Add(new PortalAction
        {
            Time = time.GetUtcNow(),
            UserId = user.Id,
            UserName = user.Name,
            Action = action,
            TargetType = targetType,
            TargetId = targetId,
            Data = data?.ToJsonString(),
        });
        await db.SaveChangesAsync(ct);
    }
}
