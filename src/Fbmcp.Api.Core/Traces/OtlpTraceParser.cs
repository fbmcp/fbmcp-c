// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json.Nodes;

namespace Fbmcp.Api.Core.Traces;

/// <summary>Parses OTLP/HTTP JSON (<c>ExportTraceServiceRequest</c>) payloads into native <see cref="IngestSpanInput"/> records.</summary>
internal static class OtlpTraceParser
{
    public static Dictionary<string, List<IngestSpanInput>> ParseResourceSpans(JsonObject payload, string defaultWorkspace)
    {
        var byWs = new Dictionary<string, List<IngestSpanInput>>(StringComparer.OrdinalIgnoreCase);
        if (payload["resourceSpans"] is not JsonArray resourceSpans) return byWs;

        foreach (JsonNode? rsNode in resourceSpans)
        {
            if (rsNode is not JsonObject rs) continue;
            JsonObject resAttrs = ExtractAttrs(rs["resource"]?["attributes"] as JsonArray);
            string service = resAttrs["service.name"]?.GetValue<string>() is { Length: > 0 } sn ? sn : "unknown-service";
            string ws = resAttrs["fbmcp.workspace"]?.GetValue<string>() is { Length: > 0 } w ? w : defaultWorkspace;
            string? entity = resAttrs["host.name"]?.GetValue<string>() ?? resAttrs["fbmcp.entity"]?.GetValue<string>();

            if (rs["scopeSpans"] is not JsonArray scopeSpans) continue;
            if (!byWs.TryGetValue(ws, out List<IngestSpanInput>? list))
            {
                list = [];
                byWs[ws] = list;
            }

            foreach (JsonNode? ssNode in scopeSpans)
            {
                if (ssNode is not JsonObject ss || ss["spans"] is not JsonArray spans) continue;
                foreach (JsonNode? spNode in spans)
                {
                    if (spNode is not JsonObject sp) continue;
                    string? spanId = sp["spanId"]?.GetValue<string>();
                    string? traceId = sp["traceId"]?.GetValue<string>();
                    if (string.IsNullOrWhiteSpace(spanId) || string.IsNullOrWhiteSpace(traceId)) continue;

                    string? parentId = sp["parentSpanId"]?.GetValue<string>();
                    if (string.IsNullOrWhiteSpace(parentId)) parentId = null;
                    string op = sp["name"]?.GetValue<string>() is { Length: > 0 } nm ? nm : "span";
                    long startNs = ParseNano(sp["startTimeUnixNano"]);
                    long endNs = ParseNano(sp["endTimeUnixNano"]);
                    DateTimeOffset startedAt = startNs > 0
                        ? DateTimeOffset.FromUnixTimeMilliseconds(startNs / 1_000_000)
                        : DateTimeOffset.UtcNow;
                    double durationMs = endNs > startNs ? (endNs - startNs) / 1_000_000.0 : 0;

                    int kindCode = sp["kind"]?.GetValue<int>() ?? 0;
                    string kind = kindCode switch { 2 => "server", 3 => "client", 4 => "producer", 5 => "consumer", _ => "internal" };
                    int statusCode = sp["status"]?["code"]?.GetValue<int>() ?? 0;
                    string status = statusCode == 2 ? "error" : "ok";
                    string? statusMsg = sp["status"]?["message"]?.GetValue<string>();
                    JsonObject attrs = ExtractAttrs(sp["attributes"] as JsonArray);

                    list.Add(new IngestSpanInput(
                        spanId, traceId, parentId, service, op, kind, status, statusMsg, startedAt, durationMs, entity, attrs));
                }
            }
        }
        return byWs;
    }

    private static JsonObject ExtractAttrs(JsonArray? arr)
    {
        var obj = new JsonObject();
        if (arr is null) return obj;
        foreach (JsonNode? item in arr)
        {
            if (item is not JsonObject kv) continue;
            string? key = kv["key"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(key) || kv["value"] is not JsonObject val) continue;
            JsonNode? v = val["stringValue"] ?? val["intValue"] ?? val["doubleValue"] ?? val["boolValue"];
            if (v is not null) obj[key] = v.DeepClone();
        }
        return obj;
    }

    private static long ParseNano(JsonNode? node)
    {
        if (node is null) return 0;
        if (node is JsonValue jv && jv.TryGetValue(out long l)) return l;
        return long.TryParse(node.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed) ? parsed : 0;
    }
}
