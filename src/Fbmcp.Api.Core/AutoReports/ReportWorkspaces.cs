// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using Fbmcp.Api.Core.Configs;
using Fbmcp.Api.Core.Rules;

namespace Fbmcp.Api.Core.AutoReports;

/// <summary>A field of a dataset as the reports show it.</summary>
internal sealed record ReportField(string Name, string Label, string Format, string? Unit, string Agg);

/// <summary>A workflow of a workspace: its role on the dashboard, and the fields its slots name.</summary>
internal sealed record ReportWorkflow(string Id, string? Role, bool RulesOnly, JsonObject? Dataset)
{
    /// <summary>"deposit-errors" as "Deposit errors".</summary>
    public string Title => RuleDisplay.Words(Id);

    /// <summary>The fields a slot names, in order: it holds one name or a list.</summary>
    public IReadOnlyList<string> Slot(string? name)
    {
        JsonNode? slot = name is null ? null : Dataset?["dashboard"]?["slots"]?[name];
        return slot is JsonArray many ? [.. many.Select(RuleDisplay.Text).OfType<string>()] : RuleDisplay.Text(slot) is { } one ? [one] : [];
    }

    public ReportField Field(string name)
    {
        var f = Dataset?["fields"]?[name] as JsonObject;
        return new ReportField(name, RuleDisplay.Text(f?["label"]) ?? RuleDisplay.Words(name), RuleDisplay.Text(f?["format"]) ?? "",
            RuleDisplay.Text(f?["unit"]), RuleDisplay.Text(f?["defaultAgg"]) ?? "avg");
    }

    /// <summary>True when the field may be shown to everyone who reads the report.</summary>
    public bool MayShow(string field) => !Datasets.Personal(Dataset).Contains(field);

    public string? SourceLabel => RuleDisplay.Text(Dataset?["source"]?["label"]);
}

/// <summary>
/// The workflows that make one workspace, grouped like daph's <c>resolveWorkspaces</c>: by
/// <c>dataset.dashboard.title</c>, and a workflow without one on its own.
/// </summary>
internal sealed record ReportWorkspace(string Title, string Preset, IReadOnlyList<ReportWorkflow> Workflows)
{
    public IReadOnlyList<ReportWorkflow> WithRows => [.. Workflows.Where(w => !w.RulesOnly)];

    public IReadOnlyList<string> Ids => [.. Workflows.Select(w => w.Id)];

    /// <summary>Labels that only say what was read, not what the data is about.</summary>
    private static readonly string[] Generic = ["workbook", "spreadsheet", "file", "csv", "sheet", "archive", "upload", "source"];

    /// <summary>What the workspace calls a source: "Terminal".</summary>
    public string EntityLabel => WithRows.Select(w => w.SourceLabel)
        .FirstOrDefault(l => l is not null && !Generic.Contains(l, StringComparer.OrdinalIgnoreCase)) ?? "Source";

    /// <summary>The workflows of these roles, or every workflow with rows when none has one.</summary>
    public IReadOnlyList<ReportWorkflow> OfRoles(IReadOnlyList<string>? roles)
    {
        ReportWorkflow[] found = [.. WithRows.Where(w => roles is not null && w.Role is not null && roles.Contains(w.Role, StringComparer.Ordinal))];
        return found.Length > 0 ? found : WithRows;
    }

    /// <summary>The dataset as daph reads it: a dashboard block that names no known vertical does not count at all.</summary>
    private static JsonObject? Read(JsonObject? dataset)
    {
        if (dataset?["dashboard"] is not { } dashboard || (dashboard is JsonObject d && Presets.IsKnown(RuleDisplay.Text(d["preset"])))) return dataset;
        JsonObject plain = dataset.DeepClone().AsObject();
        plain.Remove("dashboard");
        return plain;
    }

    /// <param name="datasets">The dataset of each workflow's latest revision, by workflow id.</param>
    public static IReadOnlyList<ReportWorkspace> Of(IReadOnlyDictionary<string, JsonObject?> datasets) =>
        [.. datasets.Select(d => KeyValuePair.Create(d.Key, Read(d.Value))).OrderBy(d => d.Key, StringComparer.Ordinal)
            .GroupBy(d => RuleDisplay.Text(d.Value?["dashboard"]?["title"])?.Trim() is { Length: > 0 } t ? "t:" + t : "w:" + d.Key, StringComparer.Ordinal)
            .Where(g => g.Any(d => !Datasets.IsRulesOnly(d.Value)))
            .Select(g =>
            {
                // A named vertical wins over one guessed from the fields.
                KeyValuePair<string, JsonObject?> first = g.FirstOrDefault(d => Presets.IsKnown(RuleDisplay.Text(d.Value?["dashboard"]?["preset"])), g.First());
                return new ReportWorkspace(g.Key[2..], Presets.Of(first.Value, first.Key),
                    [.. g.Select(d => new ReportWorkflow(d.Key, RuleDisplay.Text(d.Value?["dashboard"]?["role"]), Datasets.IsRulesOnly(d.Value), d.Value))]);
            })
            .OrderBy(w => w.Title, StringComparer.Ordinal)];
}
