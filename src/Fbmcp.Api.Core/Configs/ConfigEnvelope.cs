// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json.Nodes;

namespace Fbmcp.Api.Core.Configs;

/// <summary>The result of checking a workflow config's envelope.</summary>
internal sealed record EnvelopeResult(JsonObject Config, IReadOnlyList<string> Errors, IReadOnlyList<string> Warnings, int? SchemaVersion, string? Description)
{
    public bool Ok => Errors.Count == 0;
}

/// <summary>
/// Checks the shape of a workflow config, not its content (docs/features/configs.md). The agent runs the
/// full checks with the native libraries when it pulls, so newer fbmcp-w configs pass here unchanged.
/// </summary>
internal static class ConfigEnvelope
{
    /// <summary>The sections fbmcp-w's workflow schema has; each must be an object when present.</summary>
    public static readonly IReadOnlyList<string> Sections = ["extract", "parse", "report", "bridge", "terminal", "summary", "audit", "categories", "rules", "dataset"];

    private static readonly HashSet<string> Known = new(["schemaVersion", "id", "description", "derive", .. Sections], StringComparer.Ordinal);

    public static EnvelopeResult Check(string workflowId, JsonNode? node, int maxSchemaVersion, int maxBytes)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        if (node is not JsonObject input)
        {
            return new EnvelopeResult([], ["config must be a JSON object"], warnings, null, null);
        }
        var config = (JsonObject)input.DeepClone();
        config.Remove("revision");
        config.Remove("$schema");
        if (Encoding.UTF8.GetByteCount(config.ToJsonString()) > maxBytes)
        {
            errors.Add($"config is larger than {maxBytes} bytes");
        }

        if (config.TryGetPropertyValue("id", out JsonNode? id))
        {
            if (id is not JsonValue v || !v.TryGetValue(out string? s) || s != workflowId)
            {
                errors.Add($"id must be the string \"{workflowId}\"");
            }
        }

        int? schemaVersion = null;
        if (config.TryGetPropertyValue("schemaVersion", out JsonNode? sv))
        {
            if (sv is JsonValue v && v.TryGetValue(out long n) && n >= 1 && n <= int.MaxValue)
            {
                schemaVersion = (int)n;
                if (n > maxSchemaVersion)
                {
                    warnings.Add($"schemaVersion {n} is newer than fbmcp-c knows ({maxSchemaVersion}); it is stored unchanged");
                }
            }
            else
            {
                errors.Add("schemaVersion must be an integer of 1 or more");
            }
        }

        string? description = null;
        if (config.TryGetPropertyValue("description", out JsonNode? d) && d is not null)
        {
            if (d is JsonValue dv && dv.TryGetValue(out string? text))
            {
                description = text;
            }
            else
            {
                errors.Add("description must be a string or null");
            }
        }

        foreach (string section in Sections)
        {
            if (config.TryGetPropertyValue(section, out JsonNode? value) && value is not JsonObject)
            {
                errors.Add($"{section} must be an object");
            }
        }
        if (config.TryGetPropertyValue("derive", out JsonNode? deriveNode) && deriveNode is not null && deriveNode is not JsonArray)
        {
            errors.Add("derive must be an array");
        }

        WorkflowViews.Check(workflowId, config, errors);

        foreach (string key in config.Select(p => p.Key).Where(k => !Known.Contains(k)))
        {
            warnings.Add($"unknown top-level key \"{key}\"; it is stored unchanged");
        }

        if (!HasIngestReporter(config, "report", "/ingest/rows"))
        {
            warnings.Add("no http reporter in report.reporters sends rows to fbmcp-c (/ingest/rows)");
        }
        if (!HasIngestReporter(config, "summary", "/ingest/summaries"))
        {
            warnings.Add("no http reporter in summary.reporters sends summaries to fbmcp-c (/ingest/summaries)");
        }
        return new EnvelopeResult(config, errors, warnings, schemaVersion, description);
    }

    private static bool HasIngestReporter(JsonObject config, string section, string path) =>
        config[section] is JsonObject s && s["reporters"] is JsonArray reporters
        && reporters.OfType<JsonObject>().Any(r =>
            r["type"]?.GetValueKind() == System.Text.Json.JsonValueKind.String && r["type"]!.GetValue<string>() == "http"
            && r["url"]?.GetValueKind() == System.Text.Json.JsonValueKind.String
            && Uri.TryCreate(r["url"]!.GetValue<string>(), UriKind.Absolute, out Uri? u)
            && u.AbsolutePath.EndsWith(path, StringComparison.Ordinal));
}
