// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using Fbmcp.Api.Core.Dashboards;

namespace Fbmcp.Api.Core.Configs;

/// <summary>
/// Checks a workflow's views (<c>dataset.views</c>, docs/features/configs.md): the charts its owners chose. A view is a
/// tile spec without a workflow (it is the config's own) and without a range (it follows the portal's range), checked
/// with the dashboards' tile rules, so any view can be pinned to a dashboard. Fields must have the right role in the
/// same dataset, and personal fields are never charted.
/// </summary>
internal static class WorkflowViews
{
    public const int Max = 20;

    public static void Check(string workflowId, JsonObject config, List<string> errors)
    {
        if (config["dataset"] is not JsonObject dataset || !dataset.TryGetPropertyValue("views", out JsonNode? node)) return;
        if (node is not JsonArray views)
        {
            errors.Add("dataset.views must be an array of tile specs");
            return;
        }
        if (views.Count > Max) errors.Add($"dataset.views: at most {Max} views");
        var roles = new Dictionary<string, string>(StringComparer.Ordinal);
        if (dataset["fields"] is JsonObject fields)
        {
            foreach (KeyValuePair<string, JsonNode?> f in fields)
            {
                if (Datasets.FieldRoleOf(f.Value) is { } role) roles[f.Key] = role;
            }
        }
        // fbmcp-w adds up the subject field like a dimension (datasets.md), so a view may rank subjects.
        if (dataset["subject"]?["field"] is JsonValue sf && sf.TryGetValue(out string? subject) && subject.Length > 0
            && roles.GetValueOrDefault(subject) != Datasets.PersonalRole)
        {
            roles[subject] = "dimension";
        }
        for (int i = 0; i < views.Count; i++)
        {
            string prefix = $"dataset.views[{i}].";
            var problems = new Dictionary<string, string[]>();
            if (TileSpecs.Parse(views[i], prefix, problems) is { } view)
            {
                Check(workflowId, view, roles, prefix, problems);
            }
            errors.AddRange(problems.Select(p => $"{p.Key}: {p.Value[0]}"));
        }
    }

    private static void Check(string workflowId, TileSpec v, Dictionary<string, string> roles, string prefix, Dictionary<string, string[]> problems)
    {
        void Error(string field, string message) => problems[prefix + field] = [message];
        if (TileSpecs.IsStatus(v.Kind) || v.Kind == TileKind.Workflows)
        {
            Error("kind", "a view shows this workflow's data: not attention, runs, agents, note or workflows");
            return;
        }
        if (v.Workflow is not null || v.Workflows is not null) Error("workflow", "a view belongs to its workflow; leave workflow out");
        if (v.DimensionWorkflow is not null) Error("dimensionWorkflow", "a view groups by its own dataset; leave dimensionWorkflow out");
        if (v.Dimension2Workflow is not null) Error("dimension2Workflow", "a view groups by its own dataset; leave dimension2Workflow out");
        if (v.Range is not null || v.From is not null || v.To is not null) Error("range", "a view follows the portal's range; leave range, from and to out");
        // Checked as the tile it becomes: this workflow, and a range where the kind needs one.
        TileSpecs.Check(v with
        {
            Workflow = workflowId,
            Workflows = null,
            Range = TileSpecs.IsMeasureKind(v.Kind) || v.Kind == TileKind.Query ? null : "last_7d",
            From = null,
            To = null,
        }, prefix, problems);

        string? Role(string field) => roles.GetValueOrDefault(field);
        if (v.SeriesBy is { Length: > 0 } sb && sb != "@source" && Role(sb) == Datasets.PersonalRole)
            Error("seriesBy", $"'{sb}' is personal; it is never charted");
        if (v.Filters is { Count: > 0 })
        {
            for (int i = 0; i < v.Filters.Count; i++)
            {
                TileFilterSpec f = v.Filters[i];
                if (!string.IsNullOrEmpty(f.Workflow) && f.Workflow != workflowId)
                    Error($"filters[{i}].workflow", "a view filters its own dataset; leave workflow out");
                if (!f.Field.StartsWith('@') && Role(f.Field) == Datasets.PersonalRole)
                    Error($"filters[{i}].field", $"'{f.Field}' is personal; it is never filtered or charted");
            }
        }
        if (v.GroupBy is { Count: > 0 })
        {
            for (int i = 0; i < v.GroupBy.Count; i++)
            {
                string gb = v.GroupBy[i];
                if (!gb.StartsWith('@') && Role(gb) == Datasets.PersonalRole)
                    Error($"groupBy[{i}]", $"'{gb}' is personal; it is never charted");
            }
        }
        if (v.Measure is { Length: > 0 } m)
        {
            if (v.Kind != TileKind.Query && Role(m) != "measure") Error("measure", $"'{m}' is not a measure field of this dataset");
            else if (Role(m) == Datasets.PersonalRole) Error("measure", $"'{m}' is personal; it is never charted");
        }
        if (v.Dimension is { Length: > 0 } d && d != "@source" && d != "@time")
        {
            if (v.Kind != TileKind.Query && Role(d) != "dimension")
                Error("dimension", $"'{d}' is not a dimension field of this dataset, its subject, or @source");
            else if (Role(d) == Datasets.PersonalRole) Error("dimension", $"'{d}' is personal; it is never charted");
        }
        if (v.Dimension2 is { Length: > 0 } d2)
        {
            if (v.Kind != TileKind.Query && Role(d2) != "dimension")
                Error("dimension2", $"'{d2}' is not a dimension field of this dataset");
            else if (Role(d2) == Datasets.PersonalRole) Error("dimension2", $"'{d2}' is personal; it is never charted");
        }
        if (v.Attr is { } a && Role(a) == Datasets.PersonalRole) Error("attr", $"'{a}' is personal; it is never charted");
    }
}
