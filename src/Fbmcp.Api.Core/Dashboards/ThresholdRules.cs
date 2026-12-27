// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;

namespace Fbmcp.Api.Core.Dashboards;

/// <summary>The thresholds a workflow or a tile may override, and the smallest value each accepts.</summary>
internal static class ThresholdRules
{
    private static readonly Dictionary<string, double> Minimums = new(StringComparer.Ordinal)
    {
        ["eventsRatio"] = 1,
        ["eventsMinExtra"] = 0,
        ["terminalRatio"] = 1,
        ["terminalMinExtra"] = 0,
        ["failRatio"] = 1,
        ["failMin"] = 0,
        ["slowRatio"] = 1,
        ["slowMin"] = 0,
    };

    public static IReadOnlyCollection<string> All => Minimums.Keys;

    /// <summary>Adds an error under <paramref name="prefix"/> + the key for each entry that is not one of <paramref name="allowed"/> or too small.</summary>
    public static void Check(JsonObject? thresholds, IReadOnlyCollection<string> allowed, string prefix, Dictionary<string, string[]> errors)
    {
        foreach ((string key, JsonNode? value) in thresholds ?? [])
        {
            if (!Minimums.TryGetValue(key, out double min)) errors[prefix + key] = ["not a threshold"];
            else if (!allowed.Contains(key)) errors[prefix + key] = [$"not used here; give only {string.Join(", ", allowed)}"];
            else if (value is not JsonValue v || !v.TryGetValue(out double n) || !double.IsFinite(n) || n < min) errors[prefix + key] = [$"a number of at least {min}"];
        }
    }
}
