// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.RegularExpressions;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.Core.SavedFilters;

/// <summary>One condition on a field of the datasets that have it: one of <see cref="Values"/> and/or a number from <see cref="Min"/> to <see cref="Max"/>.</summary>
internal sealed record SavedFilterCondition(string Field, IReadOnlyList<string>? Values, double? Min, double? Max);

/// <summary>
/// A named set of filters for the portal's top bar (docs/features/saved-filters.md): a time (a preset such as "30d", or
/// from/to UTC days), workflows, a source, and conditions on dimensions and measures.
/// </summary>
internal sealed record SavedFilter(
    string Name, string? Range, string? From, string? To, IReadOnlyList<string>? Workflows, string? Terminal,
    IReadOnlyList<SavedFilterCondition>? Where);

/// <summary>A user's saved filters and the version their ETag is made from.</summary>
internal sealed record SavedFiltersDocument(IReadOnlyList<SavedFilter> Filters, int Version)
{
    public string ETag => $"\"f{Version}\"";
}

/// <summary>
/// Each user's saved filters: one list per user, read and replaced whole, like workflow groups. A filter may name a
/// workflow or field that no longer exists; the portal leaves it out.
/// </summary>
internal sealed partial class SavedFilterService(FbmcpDbContext db, TimeProvider time)
{
    public const int MaxFilters = 50;
    public const int MaxName = 40;
    public const int MaxWorkflows = 20;
    public const int MaxConditions = 12;
    public const int MaxValues = 200;
    public const int MaxText = 128;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}$")]
    private static partial Regex Day();

    /// <summary>Checks the filters and returns them trimmed. Errors are keyed by field ("filters[1].name").</summary>
    public static List<SavedFilter> Check(IReadOnlyList<SavedFilter?>? filters, Dictionary<string, string[]> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        filters ??= [];
        var result = new List<SavedFilter>();
        if (filters.Count > MaxFilters)
        {
            errors["filters"] = [$"at most {MaxFilters} filters"];
            return result;
        }
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < filters.Count; i++)
        {
            string at = $"filters[{i}].";
            if (filters[i] is not { } f)
            {
                errors[$"filters[{i}]"] = ["a filter with a name"];
                continue;
            }
            string name = f.Name?.Trim() ?? "";
            if (name.Length is 0 or > MaxName) errors[at + "name"] = [$"1-{MaxName} characters"];
            else if (!names.Add(name)) errors[at + "name"] = ["used by another filter"];

            string? range = string.IsNullOrWhiteSpace(f.Range) ? null : f.Range.Trim();
            string? from = string.IsNullOrWhiteSpace(f.From) ? null : f.From.Trim();
            string? to = string.IsNullOrWhiteSpace(f.To) ? null : f.To.Trim();
            if (range is not null && (range.Length > 16 || from is not null || to is not null)) errors[at + "range"] = ["a preset, or from and to, not both"];
            else if ((from is null) != (to is null)) errors[at + "from"] = ["from and to come together"];
            else if (from is not null && (!Day().IsMatch(from) || !Day().IsMatch(to!) || string.CompareOrdinal(to, from) <= 0)) errors[at + "from"] = ["UTC days yyyy-mm-dd, with to after from"];

            List<string> workflows = [.. (f.Workflows ?? []).Distinct(StringComparer.Ordinal)];
            if (workflows.Count > MaxWorkflows || workflows.Any(w => !Ids.IsWorkflowId(w))) errors[at + "workflows"] = [$"at most {MaxWorkflows} workflow ids: lowercase letters, digits, '_', '-'"];

            string? terminal = string.IsNullOrWhiteSpace(f.Terminal) ? null : f.Terminal.Trim();
            if (terminal is { Length: > MaxText }) errors[at + "terminal"] = [$"at most {MaxText} characters"];

            var conditions = new List<SavedFilterCondition>();
            IReadOnlyList<SavedFilterCondition> where = f.Where ?? [];
            if (where.Count > MaxConditions) errors[at + "where"] = [$"at most {MaxConditions} conditions"];
            else
            {
                for (int c = 0; c < where.Count; c++)
                {
                    SavedFilterCondition w = where[c];
                    string field = w?.Field?.Trim() ?? "";
                    List<string> values = [.. (w?.Values ?? []).Select(v => v?.Trim() ?? "").Where(v => v.Length > 0).Distinct(StringComparer.Ordinal)];
                    if (field.Length is 0 or > MaxText) errors[$"{at}where[{c}].field"] = [$"1-{MaxText} characters"];
                    else if (values.Count > MaxValues || values.Any(v => v.Length > 512)) errors[$"{at}where[{c}].values"] = [$"at most {MaxValues} values of 512 characters"];
                    else if (values.Count == 0 && w!.Min is null && w.Max is null) errors[$"{at}where[{c}]"] = ["values, min or max"];
                    else if (w!.Min is { } lo && w.Max is { } hi && hi < lo) errors[$"{at}where[{c}].max"] = ["not below min"];
                    else conditions.Add(new SavedFilterCondition(field, values.Count == 0 ? null : values, w.Min, w.Max));
                }
            }
            result.Add(new SavedFilter(name, range, from, to, workflows, terminal, conditions));
        }
        return result;
    }

    /// <summary>The user's filters; none (version 0) before the first save.</summary>
    public async Task<SavedFiltersDocument> GetAsync(string ownerId, CancellationToken ct)
    {
        SavedFilterList? row = await db.SavedFilters.AsNoTracking().FirstOrDefaultAsync(x => x.OwnerId == ownerId, ct);
        return row is null ? new SavedFiltersDocument([], 0) : From(row);
    }

    /// <summary>Replaces the user's filters. With <paramref name="ifMatch"/>, only when it is still the current ETag; otherwise null (stale).</summary>
    public async Task<SavedFiltersDocument?> SaveAsync(string ownerId, string? ifMatch, IReadOnlyList<SavedFilter> filters, CancellationToken ct)
    {
        SavedFilterList? row = await db.SavedFilters.FirstOrDefaultAsync(x => x.OwnerId == ownerId, ct);
        string current = new SavedFiltersDocument([], row?.Version ?? 0).ETag;
        if (!string.IsNullOrWhiteSpace(ifMatch) && ifMatch.Trim() != current) return null;
        if (row is null)
        {
            row = new SavedFilterList { OwnerId = ownerId };
            db.SavedFilters.Add(row);
        }
        row.Filters = JsonSerializer.Serialize(filters, Json);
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

    private static SavedFiltersDocument From(SavedFilterList row) =>
        new(JsonSerializer.Deserialize<List<SavedFilter>>(row.Filters, Json) ?? [], row.Version);
}
