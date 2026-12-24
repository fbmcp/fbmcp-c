// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Fbmcp.Api.Core.AutoReports;

/// <summary>The kinds of section an automatic report can have. Each one works for every vertical.</summary>
internal static class SectionKinds
{
    public const string Summary = "summary";
    public const string Figures = "figures";
    public const string Issues = "issues";
    public const string Rules = "rules";
    public const string Ranking = "ranking";
    public const string Breakdown = "breakdown";
    public const string Coverage = "coverage";

    public static readonly IReadOnlyList<string> All = [Summary, Figures, Issues, Rules, Ranking, Breakdown, Coverage];
}

/// <summary>
/// One key figure: how many rows the workflows of a role have, or, with <see cref="Slot"/>, the measures that the role's
/// workflow names in that slot, each by its own <c>defaultAgg</c>. Role "*" is every workflow that no other figure names.
/// </summary>
internal sealed record RecipeFigure
{
    public required string Role { get; init; }
    public string? Label { get; init; }
    public string? Slot { get; init; }
}

/// <summary>A section of a recipe. Which fields count depends on <see cref="Kind"/> (docs/features/automatic-reports.md).</summary>
internal sealed record RecipeSection
{
    public required string Kind { get; init; }

    /// <summary>The section's title; <c>{entity}</c> and <c>{entities}</c> become the workspace's own word ("terminals").</summary>
    public string? Heading { get; init; }

    /// <summary>Ranking and breakdown: only workflows with these roles. Empty, or none found: every workflow with rows.</summary>
    public IReadOnlyList<string>? Roles { get; init; }

    /// <summary>Ranking and breakdown: the slot of <c>dataset.dashboard.slots</c> that names the field.</summary>
    public string? Slot { get; init; }

    /// <summary>Ranking: the slot that names the measure to rank by. Empty: the number of rows.</summary>
    public string? Measure { get; init; }

    public IReadOnlyList<RecipeFigure>? Figures { get; init; }

    /// <summary>Figures: also the workspace's rules that have good or bad results.</summary>
    public bool Rules { get; init; }

    /// <summary>Issues: the kinds of docs/features/reports.md to list.</summary>
    public IReadOnlyList<string>? Issues { get; init; }

    /// <summary>Coverage: also name the sources that sent nothing.</summary>
    public bool Sources { get; init; }
}

/// <summary>
/// What a vertical's automatic report holds: its sections in order. Recipes name roles and slots of the workflow configs,
/// never fields, so the code that builds a report knows no vertical. One embedded JSON file per vertical in Recipes/.
/// </summary>
internal sealed record ReportRecipe
{
    public required string Preset { get; init; }
    public required IReadOnlyList<RecipeSection> Sections { get; init; }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    /// <summary>The shipped recipes by vertical. A vertical without one has no automatic reports.</summary>
    public static readonly IReadOnlyDictionary<string, ReportRecipe> Shipped = LoadShipped();

    public static ReportRecipe Parse(string json)
    {
        ReportRecipe r = JsonSerializer.Deserialize<ReportRecipe>(json, Json) ?? throw new JsonException("an empty recipe");
        if (r.Sections.FirstOrDefault(s => !SectionKinds.All.Contains(s.Kind, StringComparer.Ordinal)) is { } unknown)
        {
            throw new JsonException($"unknown section kind '{unknown.Kind}'");
        }
        return r;
    }

    private static Dictionary<string, ReportRecipe> LoadShipped()
    {
        Assembly a = typeof(ReportRecipe).Assembly;
        var found = new Dictionary<string, ReportRecipe>(StringComparer.Ordinal);
        foreach (string name in a.GetManifestResourceNames().Where(n => n.StartsWith("recipe:", StringComparison.Ordinal)))
        {
            using var reader = new StreamReader(a.GetManifestResourceStream(name)!);
            ReportRecipe r = Parse(reader.ReadToEnd());
            found.Add(r.Preset, r);
        }
        return found;
    }
}
