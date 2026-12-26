// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.Core.Configs;

/// <summary>
/// The <c>dataset</c> block of each workflow's latest revision (docs/features/datasets.md): what the rows are, and
/// which fields are personal. The latest revision decides for every row of the workflow, old rows included, so a
/// field marked personal today is masked in rows sent before.
/// </summary>
internal sealed class Datasets(FbmcpDbContext db)
{
    public const string PersonalRole = "personal";

    /// <summary>The dataset block of each workflow's latest revision, by workflow id; null when it has none.</summary>
    public Task<Dictionary<string, JsonObject?>> OfAsync(IReadOnlyCollection<string>? workflowIds, CancellationToken ct) =>
        ReadAsync(workflowIds, Dataset, ct);

    /// <summary>What each workflow's latest revision reads, by workflow id: "api", "db", "plug", or null for archives.</summary>
    public Task<Dictionary<string, string?>> SourceKindsAsync(IReadOnlyCollection<string> workflowIds, CancellationToken ct) =>
        ReadAsync(workflowIds, SourceKind, ct);

    private async Task<Dictionary<string, T>> ReadAsync<T>(IReadOnlyCollection<string>? workflowIds, Func<string, T> read, CancellationToken ct)
    {
        IQueryable<WorkflowRevision> q =
            from w in db.Workflows.AsNoTracking()
            join r in db.WorkflowRevisions.AsNoTracking() on new { Id = w.Id, Rev = w.LatestRevision } equals new { Id = r.WorkflowId, Rev = r.Revision }
            select r;
        if (workflowIds is not null)
        {
            q = q.Where(r => workflowIds.Contains(r.WorkflowId));
        }
        List<(string WorkflowId, string Config)> rows = [.. (await q.Select(r => new { r.WorkflowId, r.Config }).ToListAsync(ct))
            .Select(r => (r.WorkflowId, r.Config))];
        return rows.ToDictionary(r => r.WorkflowId, r => read(r.Config), StringComparer.Ordinal);
    }

    /// <summary>
    /// Each dedupe workflow's stored data, by workflow id (docs/features/datasets.md): its last deduped run, when, and
    /// how many rows are stored now. Workflows with no deduped run are left out.
    /// </summary>
    public async Task<Dictionary<string, DedupedData>> DedupedAsync(IReadOnlyCollection<string> workflowIds, CancellationToken ct) =>
        (await db.Runs.AsNoTracking()
            .Where(r => workflowIds.Contains(r.WorkflowId) && r.Dedupe == DedupeStates.Done)
            .GroupBy(r => r.WorkflowId)
            .Select(g => new
            {
                WorkflowId = g.Key,
                RunId = g.Max(r => r.RunId),
                At = g.Max(r => r.DedupeAt),
                Rows = g.Sum(r => r.RowCount),
            })
            .ToListAsync(ct))
        .ToDictionary(x => x.WorkflowId, x => new DedupedData(x.WorkflowId, x.RunId!, x.At ?? DateTimeOffset.UnixEpoch, x.Rows), StringComparer.Ordinal);

    /// <summary>The personal fields of each workflow that has any, by workflow id.</summary>
    public async Task<Dictionary<string, HashSet<string>>> PersonalAsync(IReadOnlyCollection<string>? workflowIds, CancellationToken ct)
    {
        var result = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach ((string id, JsonObject? dataset) in await OfAsync(workflowIds, ct))
        {
            HashSet<string> fields = Personal(dataset);
            if (fields.Count > 0) result[id] = fields;
        }
        return result;
    }

    internal static JsonObject? Dataset(string config)
    {
        try
        {
            return JsonNode.Parse(config) is JsonObject o && o["dataset"] is JsonObject d ? d : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>True when the workflow only runs rules and never has rows of its own.</summary>
    internal static bool IsRulesOnly(JsonObject? dataset) =>
        dataset?["dashboard"] is JsonObject d && d["role"] is JsonValue v && v.TryGetValue(out string? role) && role == "rules";

    internal static string? SourceKind(string config)
    {
        try
        {
            return JsonNode.Parse(config) is JsonObject o && o["source"] is JsonObject s
                && s["kind"] is JsonValue v && v.TryGetValue(out string? kind) ? kind : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    internal static string? FieldRoleOf(JsonNode? node)
    {
        if (node is JsonValue v && v.TryGetValue(out string? s)) return s;
        if (node is JsonObject o && o["role"] is JsonValue rv && rv.TryGetValue(out string? rs)) return rs;
        return null;
    }

    internal static HashSet<string> Personal(JsonObject? dataset)
    {
        var fields = new HashSet<string>(StringComparer.Ordinal);
        if (dataset?["fields"] is not JsonObject roles) return fields;
        foreach ((string field, JsonNode? role) in roles)
        {
            if (FieldRoleOf(role) == PersonalRole) fields.Add(field);
        }
        return fields;
    }
}

/// <summary>A dedupe workflow's stored data: its last deduped run, when it was deduped, and the rows stored now.</summary>
internal sealed record DedupedData(string WorkflowId, string RunId, DateTimeOffset At, long Rows);

/// <summary>
/// Hides personal values in a row (docs/features/datasets.md): each personal attribute becomes <see cref="Token"/>,
/// and so does every place its value appears in the raw line, as written or CSV-quoted. A value too short to find
/// safely (under 3 characters) masks the whole raw line instead.
/// </summary>
internal static class PersonalMask
{
    public const string Token = "•••";

    /// <summary>"raw" in the masked list: the whole raw line was replaced.</summary>
    public const string WholeRaw = "raw";

    private const int MinFindable = 3;

    /// <summary>The row's attributes and raw line with personal values hidden, and the names of what was hidden.</summary>
    public static (JsonObject Attrs, string Raw, IReadOnlyList<string> Masked) Apply(JsonObject attrs, string raw, IReadOnlySet<string> personal)
    {
        if (personal.Count == 0) return (attrs, raw, []);
        var masked = new List<string>();
        var values = new List<string>();
        var copy = (JsonObject)attrs.DeepClone();
        foreach (string field in personal.Order(StringComparer.Ordinal))
        {
            if (!copy.TryGetPropertyValue(field, out JsonNode? node) || node is null) continue;
            string value = node is JsonValue jv && jv.TryGetValue(out string? s) ? s : node.ToJsonString();
            copy[field] = Token;
            masked.Add(field);
            if (value.Length > 0) values.Add(value);
        }
        if (values.Count == 0) return (copy, raw, masked);
        if (values.Exists(v => v.Trim().Length < MinFindable))
        {
            masked.Add(WholeRaw);
            return (copy, Token, masked);
        }
        // Longest first, and the CSV-quoted form (quotes doubled) before the plain one, so no part of a value is left.
        string[] forms = [.. values
            .SelectMany(v => v.Contains('"', StringComparison.Ordinal) ? new[] { v.Replace("\"", "\"\"", StringComparison.Ordinal), v } : [v])
            .Distinct(StringComparer.Ordinal)
            .OrderByDescending(v => v.Length)];
        foreach (string form in forms)
        {
            raw = raw.Replace(form, Token, StringComparison.Ordinal);
        }
        return (copy, raw, masked);
    }
}
