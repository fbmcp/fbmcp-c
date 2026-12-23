// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fbmcp.Api.Data;

namespace Fbmcp.Api.Core.Rules;

/// <summary>An outcome in plain words, and what it means: good, bad or neutral.</summary>
internal sealed record RuleOutcomeInfo(string Label, string Tone, bool Hide);

/// <summary>The number shown beside each case: the sum of a field, or the change from one captured number to another.</summary>
internal sealed record RuleImpact(string Label, bool Change, string Field, string? From, bool LastYear, string? Unit);

/// <summary>
/// How a rule is worded and drawn (docs/features/rules.md), every default filled in, so the portal, the reports and the
/// assistant say the same. Read from the rule's <c>display</c> in the workflow config.
/// </summary>
internal sealed record RuleDisplay(
    string Question, string CaseOne, string CaseMany, IReadOnlyDictionary<string, RuleOutcomeInfo> Outcomes, string? SplitBy,
    RuleImpact? Impact, string Layout, string Show, long? MinLengthMs)
{
    public const string Good = "good", Bad = "bad", Neutral = "neutral";

    public bool IsBad(string? outcome) => outcome is not null && Outcomes.TryGetValue(outcome, out RuleOutcomeInfo? o) && o is { Tone: Bad, Hide: false };

    public bool IsHidden(string? outcome) => outcome is not null && Outcomes.TryGetValue(outcome, out RuleOutcomeInfo? o) && o.Hide;

    /// <summary>
    /// True when a finished case is itself the problem (an outage, a quiet period): the share of bad cases then says nothing,
    /// so alerts and reports compare how many there are and how long they last. Not when another outcome is good (behaviour
    /// that repeated, or did not): there the share is the answer.
    /// </summary>
    public bool CaseIsProblem => IsBad(RuleOutcomes.Completed) && !Outcomes.Values.Any(o => o is { Tone: Good, Hide: false });

    /// <summary>The display of a rule without one, or one no longer configured.</summary>
    public static RuleDisplay Default(string name) => Read(null, name, null, isCondition: false, by: null);

    /// <param name="display">The rule's <c>display</c> object, or null.</param>
    /// <param name="by">A condition rule's <c>by</c> field, which is also what its results are split by.</param>
    public static RuleDisplay Read(JsonNode? display, string name, string? description, bool isCondition, string? by, string? kind = null)
    {
        var d = display as JsonObject;
        var given = d?["outcomes"] as JsonObject;
        var outcomes = new Dictionary<string, RuleOutcomeInfo>(StringComparer.Ordinal);
        foreach (string o in RuleOutcomes.All)
        {
            JsonNode? g = given?[o];
            // An open case is a finished one that the data has not seen the end of, so it means the same.
            string tone = Text(g?["tone"]) ?? o switch
            {
                RuleOutcomes.Failed or RuleOutcomes.Timeout => Bad,
                RuleOutcomes.Open => outcomes[RuleOutcomes.Completed].Tone,
                _ => Neutral,
            };
            string label = Text(g?["label"]) ?? o switch
            {
                RuleOutcomes.Completed => "Finished",
                RuleOutcomes.Failed => "Failed",
                RuleOutcomes.Timeout => "Not finished in time",
                RuleOutcomes.Abandoned => "Started again",
                _ => "Still going when the data ends",
            };
            outcomes[o] = new RuleOutcomeInfo(label, tone, g?["hide"] is JsonValue h && h.TryGetValue(out bool hide) && hide);
        }
        RuleImpact? impact = d?["impact"] is JsonObject i && Text(i["field"]) is { } field
            ? new RuleImpact(Text(i["label"]) ?? Words(field), Text(i["kind"]) == "change", field, Text(i["from"]),
                i["lastYear"] is JsonValue ly && ly.TryGetValue(out bool last) && last, Text(i["unit"]))
            : null;
        string? splitBy = isCondition ? by : Text(d?["splitBy"]);
        string layout = Text(d?["layout"])
            ?? (impact is { Change: true } ? "change" : isCondition || kind == "duration" ? "periods" : splitBy is not null ? "groups" : "trend");
        return new RuleDisplay(
            Text(d?["question"]) ?? (string.IsNullOrWhiteSpace(description) ? Words(name) : description.Trim()),
            Text(d?["caseOne"]) ?? "case", Text(d?["caseMany"]) ?? "cases", outcomes, splitBy, impact, layout,
            Text(d?["show"]) ?? "always", ParseDuration(Text(d?["minLength"])));
    }

    /// <summary>fbmcp-w's durations: a positive number and ms, s, m or h.</summary>
    internal static long? ParseDuration(string? s)
    {
        if (s is null) return null;
        (string unit, double ms)[] units = [("ms", 1), ("s", 1000), ("m", 60_000), ("h", 3_600_000)];
        foreach ((string unit, double ms) in units)
        {
            if (s.EndsWith(unit, StringComparison.Ordinal)
                && double.TryParse(s[..^unit.Length], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double n) && n > 0)
            {
                return (long)(n * ms);
            }
        }
        return null;
    }

    /// <summary>"out-of-service" as "Out of service".</summary>
    internal static string Words(string name)
    {
        string s = name.Replace('-', ' ').Replace('_', ' ').Trim();
        return s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
    }

    internal static string? Text(JsonNode? n) =>
        n is JsonValue v && v.GetValueKind() == JsonValueKind.String && v.GetValue<string>() is { } s && !string.IsNullOrWhiteSpace(s) ? s : null;
}
