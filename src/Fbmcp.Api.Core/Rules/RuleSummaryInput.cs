// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using Fbmcp.Api.Core.Ingest;
using Fbmcp.Api.Core.Runs;
using Fbmcp.Api.Data;

namespace Fbmcp.Api.Core.Rules;

/// <summary>
/// Reads rule summary rows as fbmcp-w sends them (docs/features/rules.md): from <c>run.result</c>'s
/// <c>rules.summary</c> (camelCase, sketch an object) or from the rule summary reporter (snake_case, sketch as JSON text).
/// </summary>
internal static class RuleSummaryInput
{
    /// <summary>The row, or null when it lacks a valid rule or outcome or has an invalid sketch.</summary>
    public static RunRuleSummary? Read(JsonObject row, bool reporter, string runId, string source, DateTimeOffset now)
    {
        JsonNode? Get(string camel, string snake) => JsonValues.Get(row, reporter ? snake : camel);
        string rule = JsonValues.String(Get("rule", "rule")) ?? "";
        string outcome = JsonValues.String(Get("outcome", "outcome")) ?? "";
        if (!RuleNames.IsValid(rule) || !RuleOutcomes.All.Contains(outcome)) return null;

        long durCount = JsonValues.Long(Get("durCount", "dur_count")) ?? 0;
        RuleSketch? sketch = null;
        if (Get("durSketch", "dur_sketch") is { } sketchNode)
        {
            sketch = RuleSketch.Parse(sketchNode);
            if (sketch is null || sketch.Count != durCount) return null;
        }
        else if (durCount > 0)
        {
            return null;
        }
        string terminal = JsonValues.String(Get("terminal", "terminal")) ?? "";
        return new RunRuleSummary
        {
            RunId = runId,
            Rule = rule,
            Outcome = outcome,
            Terminal = terminal.Length <= 256 ? terminal : terminal[..256],
            Day = IngestService.CategoryDay(JsonValues.String(Get("day", "day"))),
            Count = JsonValues.Long(Get("count", "count")) ?? 0,
            DurCount = durCount,
            DurSumMs = JsonValues.Long(Get("durSumMs", "dur_sum_ms")) ?? 0,
            DurMinMs = durCount > 0 ? JsonValues.Long(Get("durMinMs", "dur_min_ms")) : null,
            DurMaxMs = durCount > 0 ? JsonValues.Long(Get("durMaxMs", "dur_max_ms")) : null,
            Sketch = sketch is { IsEmpty: false } ? sketch.ToJson() : null,
            FirstTs = JsonValues.Time(Get("firstTs", "first_ts")),
            LastTs = JsonValues.Time(Get("lastTs", "last_ts")),
            Source = source,
            ReceivedAt = now,
        };
    }
}
