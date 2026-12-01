// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Fbmcp.Api.Core.Json;

/// <summary>
/// The canonical JSON form fbmcp-w hashes (its audit entries and row_hash, docs/plan.md 1.3 and 5.6):
/// object keys sorted by ordinal order at every level, no whitespace, relaxed escaping. Written here
/// from that description, not shared with fbmcp-w (Q9); test vectors keep the two in step.
/// </summary>
internal static class CanonicalJson
{
    public static readonly JsonSerializerOptions Compact = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    /// <summary>A copy with object keys sorted, recursively.</summary>
    public static JsonNode? Sort(JsonNode? node) => node switch
    {
        JsonObject obj => new JsonObject(obj.OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => KeyValuePair.Create(p.Key, Sort(p.Value)))),
        JsonArray arr => new JsonArray(arr.Select(Sort).ToArray()),
        null => null,
        _ => node.DeepClone(),
    };

    public static string ToText(JsonNode? node) => Sort(node)?.ToJsonString(Compact) ?? "null";

    public static byte[] ToBytes(JsonNode? node) => Encoding.UTF8.GetBytes(ToText(node));

    public static string Sha256Hex(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    public static string Sha256Hex(string text) => Sha256Hex(Encoding.UTF8.GetBytes(text));

    /// <summary>Writes a JsonElement in canonical form (sorted keys, no whitespace) directly to <paramref name="w"/>.</summary>
    public static void WriteCanonical(Utf8JsonWriter w, JsonElement el)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.Object:
                w.WriteStartObject();
                var props = new List<JsonProperty>();
                foreach (JsonProperty p in el.EnumerateObject())
                {
                    props.Add(p);
                }
                if (props.Count > 1)
                {
                    props.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
                }
                for (int i = 0; i < props.Count; i++)
                {
                    w.WritePropertyName(props[i].Name);
                    WriteCanonical(w, props[i].Value);
                }
                w.WriteEndObject();
                break;
            case JsonValueKind.Array:
                w.WriteStartArray();
                foreach (JsonElement item in el.EnumerateArray())
                {
                    WriteCanonical(w, item);
                }
                w.WriteEndArray();
                break;
            default:
                el.WriteTo(w);
                break;
        }
    }
}
