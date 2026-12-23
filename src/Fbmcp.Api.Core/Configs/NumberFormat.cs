// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.Core.Configs;

/// <summary>
/// How a workflow's files write numbers (<c>parse.decimal</c>). Segments the agent sends say so themselves; this is for
/// rows that arrive as JSON and for values read out of their segments.
/// </summary>
internal static class NumberFormat
{
    public static bool DecimalComma(string? config)
    {
        if (config is null) return false;
        using var doc = JsonDocument.Parse(config);
        return doc.RootElement.TryGetProperty("parse", out JsonElement parse) && parse.ValueKind == JsonValueKind.Object
            && parse.TryGetProperty("decimal", out JsonElement mark) && mark.ValueKind == JsonValueKind.String && mark.GetString() == ",";
    }

    /// <summary>The setting of <paramref name="revision"/>, so a save in the middle of a run does not change how its rows are
    /// read; the latest one without a revision, or for a revision fbmcp-c does not have.</summary>
    public static async Task<bool> DecimalCommaAsync(FbmcpDbContext db, string workflow, CancellationToken ct, long? revision = null)
    {
        string? config = revision is null ? null : await db.WorkflowRevisions.AsNoTracking()
            .Where(r => r.WorkflowId == workflow && r.Revision == revision)
            .Select(r => r.Config)
            .FirstOrDefaultAsync(ct);
        config ??= await db.Workflows.AsNoTracking()
            .Where(w => w.Id == workflow)
            .Join(db.WorkflowRevisions.AsNoTracking(), w => new { w.Id, Rev = w.LatestRevision }, r => new { Id = r.WorkflowId, Rev = r.Revision }, (w, r) => r.Config)
            .FirstOrDefaultAsync(ct);
        return DecimalComma(config);
    }
}
