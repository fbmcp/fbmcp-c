// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using Fbmcp.Api.Core.Dashboards;

namespace Fbmcp.Api.Core.Configs;

/// <summary>
/// Checks a measures tile's fields against the datasets it reads: the measure must be a measure field of the tile's
/// workflow, and the dimension a dimension field of it (or of <c>dimensionWorkflow</c>). A tile that fails would draw
/// "no rows", so the check says which workflow has the field instead (docs/features/dashboards.md). Personal fields are
/// never charted.
/// </summary>
internal static class TileFields
{
    public static void Check(TileSpec s, IReadOnlyDictionary<string, JsonObject?> datasets, Dictionary<string, string[]> errors)
    {
        Dictionary<string, Dictionary<string, string>> roles = datasets.ToDictionary(d => d.Key, d => RolesOf(d.Value), StringComparer.Ordinal);
        Dictionary<string, string> own = !string.IsNullOrEmpty(s.Workflow) ? roles.GetValueOrDefault(s.Workflow) ?? [] : [];

        bool IsPersonalFor(string field, string? workflow)
        {
            if (string.IsNullOrEmpty(field) || field.StartsWith('@')) return false;
            if (!string.IsNullOrEmpty(workflow))
            {
                return roles.GetValueOrDefault(workflow)?.GetValueOrDefault(field) == Datasets.PersonalRole;
            }
            return roles.Values.Any(r => r.GetValueOrDefault(field) == Datasets.PersonalRole);
        }

        if (!string.IsNullOrEmpty(s.SeriesBy) && s.SeriesBy != "@source" && IsPersonalFor(s.SeriesBy, s.Workflow))
        {
            errors["seriesBy"] = [$"'{s.SeriesBy}' is personal; it is never charted"];
        }

        if (s.Filters is { Count: > 0 })
        {
            for (int i = 0; i < s.Filters.Count; i++)
            {
                TileFilterSpec f = s.Filters[i];
                if (IsPersonalFor(f.Field, f.Workflow ?? s.Workflow))
                {
                    errors[$"filters[{i}].field"] = [$"'{f.Field}' is personal; it is never filtered or charted"];
                }
            }
        }

        if (s.Kind == TileKind.Query)
        {
            if (!string.IsNullOrEmpty(s.Measure) && IsPersonalFor(s.Measure, s.Workflow))
                errors["measure"] = [$"'{s.Measure}' is personal; it is never charted"];
            if (!string.IsNullOrEmpty(s.Dimension) && IsPersonalFor(s.Dimension, s.DimensionWorkflow ?? s.Workflow))
                errors["dimension"] = [$"'{s.Dimension}' is personal; it is never charted"];
            if (!string.IsNullOrEmpty(s.Dimension2) && IsPersonalFor(s.Dimension2, s.Dimension2Workflow ?? s.Workflow))
                errors["dimension2"] = [$"'{s.Dimension2}' is personal; it is never charted"];
            if (s.GroupBy is { Count: > 0 })
            {
                for (int i = 0; i < s.GroupBy.Count; i++)
                {
                    if (IsPersonalFor(s.GroupBy[i], s.Workflow))
                        errors[$"groupBy[{i}]"] = [$"'{s.GroupBy[i]}' is personal; it is never charted"];
                }
            }
            return;
        }

        if (!TileSpecs.IsMeasureKind(s.Kind) || string.IsNullOrEmpty(s.Workflow)) return;

        if (!string.IsNullOrEmpty(s.Measure))
        {
            string role = own.GetValueOrDefault(s.Measure, "");
            if (role == Datasets.PersonalRole) errors["measure"] = [$"'{s.Measure}' is personal; it is never charted"];
            else if (role != "measure") errors["measure"] = [Wrong(s.Measure, "measure", s.Workflow, own, roles)];
        }
        if (!string.IsNullOrEmpty(s.Dimension) && s.Dimension != "@source")
        {
            string dimWorkflow = string.IsNullOrEmpty(s.DimensionWorkflow) ? s.Workflow : s.DimensionWorkflow;
            Dictionary<string, string> dim = roles.GetValueOrDefault(dimWorkflow) ?? [];
            string role = dim.GetValueOrDefault(s.Dimension, "");
            if (role == Datasets.PersonalRole) errors["dimension"] = [$"'{s.Dimension}' is personal; it is never charted"];
            else if (role != "dimension") errors["dimension"] = [Wrong(s.Dimension, "dimension", dimWorkflow, dim, roles)];
        }
        if (!string.IsNullOrEmpty(s.Dimension2))
        {
            string wf = string.IsNullOrEmpty(s.Dimension2Workflow) ? s.Workflow : s.Dimension2Workflow;
            Dictionary<string, string> dim = roles.GetValueOrDefault(wf) ?? [];
            string role = dim.GetValueOrDefault(s.Dimension2, "");
            if (role == Datasets.PersonalRole) errors["dimension2"] = [$"'{s.Dimension2}' is personal; it is never charted"];
            else if (role != "dimension") errors["dimension2"] = [Wrong(s.Dimension2, "dimension", wf, dim, roles).Replace("dimensionWorkflow", "dimension2Workflow", StringComparison.Ordinal)];
        }
    }

    private static string Wrong(string field, string wanted, string workflow, Dictionary<string, string> own, Dictionary<string, Dictionary<string, string>> all)
    {
        string[] elsewhere = [.. all.Where(w => w.Key != workflow && w.Value.GetValueOrDefault(field) == wanted).Select(w => w.Key).Order(StringComparer.Ordinal)];
        string[] have = [.. own.Where(f => f.Value == wanted).Select(f => f.Key).Order(StringComparer.Ordinal)];
        string hint = elsewhere.Length > 0
            ? wanted == "dimension"
                ? $" It is a dimension of {string.Join(", ", elsewhere)}: to group this workflow's measure by it, leave workflow as the measure's workflow and set dimensionWorkflow to {elsewhere[0]}."
                : $" It is a measure of {string.Join(", ", elsewhere)}: use that workflow, and dimensionWorkflow for a dimension that only the other one has."
            : "";
        return $"'{field}' is not a {wanted} field of {workflow} (its {wanted}s: {(have.Length > 0 ? string.Join(", ", have) : "none")}).{hint}";
    }

    /// <summary>A dataset's field roles; its subject field counts as a dimension, as fbmcp-w adds it up like one.</summary>
    internal static Dictionary<string, string> RolesOf(JsonObject? dataset)
    {
        var roles = new Dictionary<string, string>(StringComparer.Ordinal);
        if (dataset?["fields"] is JsonObject fields)
        {
            foreach (KeyValuePair<string, JsonNode?> f in fields)
            {
                if (Datasets.FieldRoleOf(f.Value) is { } role) roles[f.Key] = role;
            }
        }
        if (dataset?["subject"]?["field"] is JsonValue sf && sf.TryGetValue(out string? subject) && subject.Length > 0
            && roles.GetValueOrDefault(subject) != Datasets.PersonalRole)
        {
            roles[subject] = "dimension";
        }
        return roles;
    }
}
