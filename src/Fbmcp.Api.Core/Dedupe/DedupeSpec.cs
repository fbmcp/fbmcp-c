// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using Fbmcp.Api.Core.Configs;

namespace Fbmcp.Api.Core.Dedupe;

/// <summary>
/// What fbmcp-c needs from a dedupe workflow's latest config (docs/features/datasets.md): its key, which columns say
/// nothing about the row itself, and what its summary, categories and measures count.
/// </summary>
internal sealed record DedupeSpec(
    bool Dedupe,
    IReadOnlyList<string> Key,
    IReadOnlySet<string> NotHashed,
    IReadOnlyList<string> SummaryGroupBy,
    IReadOnlyList<string> Categories,
    IReadOnlyList<string> Measures,
    IReadOnlyList<string> Dimensions,
    string? Subject,
    IReadOnlyList<string> SubjectDimensions)
{
    /// <summary>
    /// The columns a rule row has besides its first line's own (fbmcp-w docs/features/rules.md): what the instance
    /// did, not which line started it. A flow instance is known by its rule and that first line.
    /// </summary>
    public IReadOnlySet<string> RuleColumns { get; init; } = new HashSet<string>();

    /// <summary>The columns of a rule row that say where its steps were read (file, line): never compared.</summary>
    public IReadOnlySet<string> RuleWhere { get; init; } = new HashSet<string>();

    /// <summary>The row's terminal, as a key field.</summary>
    public const string KeySource = "@source";

    /// <summary>The row's time, as a key field.</summary>
    public const string KeyTime = "@time";

    /// <summary>The dimension of each row's source (its terminal), as fbmcp-w names it.</summary>
    public const string SourceDimension = "@source";

    public static readonly DedupeSpec None = new(false, [], new HashSet<string>(), [], [], [], [], null, []);

    /// <summary>The spec of a workflow config (JSON text); <see cref="None"/> when it is not a dedupe workflow.</summary>
    public static DedupeSpec Of(string config)
    {
        JsonObject? root;
        try
        {
            root = JsonNode.Parse(config) as JsonObject;
        }
        catch (System.Text.Json.JsonException)
        {
            return None;
        }
        if (root?["dataset"] is not JsonObject dataset || !IsDedupe(dataset)) return None;

        // A value taken from a file, archive, path or sheet name says where a row was read, not what it is: the same
        // booking in tomorrow's export must match. So does a value derived from such a value (derive runs in order).
        var notHashed = new HashSet<string>(StringComparer.Ordinal);
        if (root["derive"] is JsonArray derive)
        {
            foreach (JsonObject d in derive.OfType<JsonObject>())
            {
                bool fromName = d["fromFile"] is not null || d["fromArchive"] is not null || d["fromPath"] is not null || d["fromSheet"] is not null
                    || Str(d["fromAttr"]) is { } from && notHashed.Contains(from);
                if (fromName && Str(d["name"]) is { Length: > 0 } name) notHashed.Add(name);
            }
        }

        string[] groupBy = root["summary"]?["groupBy"] is JsonArray g
            ? [.. g.Select(Str).OfType<string>()]
            : ["terminal", "day"];
        string[] categories = root["categories"]?["entries"] is JsonArray entries
            ? [.. entries.OfType<JsonObject>().Select(e => Str(e["name"])).OfType<string>().Where(n => n.Length > 0)]
            : [];

        var roles = new Dictionary<string, string>(StringComparer.Ordinal);
        if (dataset["fields"] is JsonObject fields)
        {
            foreach ((string name, JsonNode? node) in fields)
            {
                if (Datasets.FieldRoleOf(node) is { } role) roles[name] = role;
            }
        }
        string[] measures = [.. roles.Where(r => r.Value == "measure").Select(r => r.Key).Order(StringComparer.Ordinal)];
        string[] dimensions = [.. roles.Where(r => r.Value == "dimension").Select(r => r.Key).Order(StringComparer.Ordinal)];
        string? subject = Str(dataset["subject"]?["field"]) is { Length: > 0 } sf && roles.GetValueOrDefault(sf) != Datasets.PersonalRole ? sf : null;
        // As fbmcp-w adds up: the subject is a dimension too, so the portal can rank subjects.
        if (subject is not null && !dimensions.Contains(subject, StringComparer.Ordinal))
        {
            dimensions = [.. dimensions.Append(subject).Order(StringComparer.Ordinal)];
        }
        string[] subjectDims = subject is null ? [] : [.. roles.Where(r => r.Value == "dimension" && r.Key != subject).Select(r => r.Key)];

        (HashSet<string> ruleColumns, HashSet<string> ruleWhere) = RuleColumnsOf(root["rules"] as JsonObject);
        return new DedupeSpec(true, KeyOf(dataset), notHashed, groupBy, categories, measures, dimensions, subject, subjectDims)
        {
            RuleColumns = ruleColumns,
            RuleWhere = ruleWhere,
        };
    }

    /// <summary>The rule row columns of every rule, named as fbmcp-w names them (RuleConfig.StepName, CaptureName).</summary>
    private static (HashSet<string> Columns, HashSet<string> Where) RuleColumnsOf(JsonObject? rules)
    {
        var columns = new HashSet<string>(["rule", "outcome", "failed_step", "end_ts", "duration_ms", "open_ms"], StringComparer.Ordinal);
        var where = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonObject r in (rules?["entries"] as JsonArray)?.OfType<JsonObject>() ?? [])
        {
            JsonObject[] steps = [.. (r["steps"] as JsonArray)?.OfType<JsonObject>() ?? []];
            for (int i = 0; i < steps.Length; i++)
            {
                string step = Str(steps[i]["name"]) is { Length: > 0 } n ? n : "step" + (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
                columns.UnionWith([step + "_ms", step + "_file", step + "_line", step + "_raw"]);
                where.UnionWith([step + "_file", step + "_line"]);
            }
            foreach (JsonObject c in (r["capture"] as JsonArray)?.OfType<JsonObject>() ?? [])
            {
                string name = Str(c["as"]) is { Length: > 0 } a ? a : Str(c["step"]) + "_" + Str(c["attr"]);
                columns.Add(name);
            }
        }
        return (columns, where);
    }

    /// <summary>A dedupe workflow: fbmcp-c keeps each row once and computes the totals itself.</summary>
    public static bool IsDedupe(JsonObject? dataset) =>
        dataset?["dedupe"] is JsonValue v && v.TryGetValue(out bool on) && on;

    /// <summary><c>dataset.key</c>: one field name or a list of them; empty without a key.</summary>
    public static string[] KeyOf(JsonObject? dataset) => dataset?["key"] switch
    {
        JsonValue v when v.TryGetValue(out string? one) && one.Length > 0 => [one],
        JsonArray a => [.. a.Select(Str).OfType<string>().Where(s => s.Length > 0)],
        _ => [],
    };

    private static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue(out string? s) ? s : null;
}
