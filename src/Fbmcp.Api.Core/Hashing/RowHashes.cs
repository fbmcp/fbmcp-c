// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Buffers;
using System.Globalization;
using System.IO.Hashing;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fbmcp.Api.Core.Json;

namespace Fbmcp.Api.Core.Hashing;

/// <summary>The details of one reported event, as fbmcp-w's bridge wrote them (docs/plan.md 1.3).</summary>
internal sealed record RowEvent(
    JsonObject Attrs, string? Date, string File, string Inner, long Line, string Raw, string Terminal, string? Time, long? Ts);

/// <summary>row_hash, row_simhash and the embedding text, version 1 (docs/plan.md 1.3 and 5.9).</summary>
internal static class RowHashes
{
    public const int Version = 1;

    private static readonly JsonWriterOptions CanonicalWriterOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Indented = false,
        SkipValidation = true,
    };

    /// <summary>SHA-256 (32 bytes) of the canonical JSON of the event, written directly without JsonNode allocations.</summary>
    public static byte[] RowHashBytes(
        JsonElement attrs, string? date, string file, string inner, long line, string raw, string terminal, string? time, long? ts,
        ArrayBufferWriter<byte> scratch)
    {
        scratch.ResetWrittenCount();
        using (var w = new Utf8JsonWriter(scratch, CanonicalWriterOptions))
        {
            // Keys are written in exact ordinal order: attrs, date, file, inner, line, raw, terminal, time, ts.
            w.WriteStartObject();
            w.WritePropertyName("attrs"u8);
            CanonicalJson.WriteCanonical(w, attrs);
            WriteNullableString(w, "date"u8, date);
            w.WriteString("file"u8, file);
            w.WriteString("inner"u8, inner);
            w.WriteNumber("line"u8, line);
            w.WriteString("raw"u8, raw);
            w.WriteString("terminal"u8, terminal);
            WriteNullableString(w, "time"u8, time);
            if (ts is { } tsVal) w.WriteNumber("ts"u8, tsVal);
            else w.WriteNull("ts"u8);
            w.WriteEndObject();
        }
        return SHA256.HashData(scratch.WrittenSpan);
    }

    private static void WriteNullableString(Utf8JsonWriter w, ReadOnlySpan<byte> name, string? value)
    {
        if (value is null) w.WriteNull(name);
        else w.WriteString(name, value);
    }

    /// <summary>Embedding text directly from a JsonElement without allocating JsonNode trees.</summary>
    public static string EmbeddingText(
        JsonElement attrs, string file, string raw, string terminal, Dictionary<string, string>? maskCache = null, int maxLength = 2000)
    {
        var parts = new List<string>();
        if (terminal.Length > 0)
        {
            parts.Add("terminal: " + terminal);
        }
        string name = FileName(file);
        if (name.Length > 0)
        {
            parts.Add("file: " + name);
        }
        if (attrs.ValueKind == JsonValueKind.Object)
        {
            var props = new List<JsonProperty>();
            foreach (JsonProperty p in attrs.EnumerateObject())
            {
                props.Add(p);
            }
            if (props.Count > 1)
            {
                props.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
            }
            for (int i = 0; i < props.Count; i++)
            {
                JsonProperty p = props[i];
                if (p.Value.ValueKind == JsonValueKind.Array)
                {
                    var vals = new List<string>();
                    foreach (JsonElement item in p.Value.EnumerateArray())
                    {
                        vals.Add(Masker.MaskCached(ElementText(item), maskCache));
                    }
                    parts.Add(p.Name + ": " + string.Join(", ", vals));
                }
                else
                {
                    parts.Add(p.Name + ": " + Masker.MaskCached(ElementText(p.Value), maskCache));
                }
            }
        }
        parts.Add(Masker.MaskCached(raw, maskCache));
        string text = string.Join(" | ", parts);
        return text.Length <= maxLength ? text : text[..maxLength];
    }

    private static string ElementText(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => "",
        JsonValueKind.String => v.GetString() ?? "",
        _ => v.GetRawText(),
    };

    /// <summary>SHA-256 (lowercase hex) of the canonical JSON of the event's details.</summary>
    public static string RowHash(RowEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        var o = new JsonObject
        {
            ["attrs"] = e.Attrs.DeepClone(),
            ["date"] = e.Date,
            ["file"] = e.File,
            ["inner"] = e.Inner,
            ["line"] = e.Line,
            ["raw"] = e.Raw,
            ["terminal"] = e.Terminal,
            ["time"] = e.Time,
            ["ts"] = e.Ts,
        };
        return CanonicalJson.Sha256Hex(CanonicalJson.ToBytes(o));
    }

    /// <summary>The 64-bit SimHash of the event's features (masked words and word pairs, attributes, terminal, file name).</summary>
    public static long SimHash(RowEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        long[] counters = new long[64];
        bool any = false;
        void Add(string feature, int weight)
        {
            any = true;
            ulong h = XxHash64.HashToUInt64(Encoding.UTF8.GetBytes(feature));
            for (int i = 0; i < 64; i++)
            {
                counters[i] += ((h >> i) & 1) == 1 ? weight : -weight;
            }
        }

        string? previous = null;
        foreach (string token in Masker.Tokens(Masker.Mask(e.Raw)))
        {
            Add("w:" + token, 1);
            if (previous is not null)
            {
                Add("b:" + previous + " " + token, 1);
            }
            previous = token;
        }
        foreach ((string key, string value) in AttributeValues(e.Attrs))
        {
            Add("a:" + key + "=" + Masker.Mask(value), 2);
        }
        if (e.Terminal.Length > 0)
        {
            Add("t:" + e.Terminal.ToLowerInvariant(), 2);
        }
        string name = FileName(e.File);
        if (name.Length > 0)
        {
            Add("f:" + name.ToLowerInvariant(), 1);
        }
        if (!any)
        {
            return 0;
        }
        ulong result = 0;
        for (int i = 0; i < 64; i++)
        {
            if (counters[i] > 0)
            {
                result |= 1UL << i;
            }
        }
        return unchecked((long)result);
    }

    /// <summary>
    /// The text embedded for similar-meaning search: terminal, file name, attributes (sorted by key)
    /// and the masked line, joined with " | ". Date and time are left out on purpose (docs/plan.md 5.9).
    /// </summary>
    public static string EmbeddingText(RowEvent e, int maxLength = 2000)
    {
        ArgumentNullException.ThrowIfNull(e);
        var parts = new List<string>();
        if (e.Terminal.Length > 0)
        {
            parts.Add("terminal: " + e.Terminal);
        }
        string name = FileName(e.File);
        if (name.Length > 0)
        {
            parts.Add("file: " + name);
        }
        foreach (IGrouping<string, string> attr in AttributeValues(e.Attrs).GroupBy(a => a.Key, a => a.Value))
        {
            parts.Add(attr.Key + ": " + string.Join(", ", attr.Select(Masker.Mask)));
        }
        parts.Add(Masker.Mask(e.Raw));
        string text = string.Join(" | ", parts);
        return text.Length <= maxLength ? text : text[..maxLength];
    }

    /// <summary>Every attribute value, by key in ordinal order; array values one by one.</summary>
    private static IEnumerable<(string Key, string Value)> AttributeValues(JsonObject attrs)
    {
        foreach (KeyValuePair<string, JsonNode?> p in attrs.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (p.Value is JsonArray arr)
            {
                foreach (JsonNode? v in arr)
                {
                    yield return (p.Key, ValueText(v));
                }
            }
            else
            {
                yield return (p.Key, ValueText(p.Value));
            }
        }
    }

    private static string ValueText(JsonNode? v) => v switch
    {
        null => "",
        JsonValue jv when jv.TryGetValue(out string? s) => s,
        _ => v.ToJsonString(),
    };

    private static string FileName(string path)
    {
        int i = Math.Max(path.LastIndexOf('/'), path.LastIndexOf('\\'));
        return i < 0 ? path : path[(i + 1)..];
    }

    /// <summary>A hex string of 64 characters as 32 bytes, or null.</summary>
    public static byte[]? ParseHash(string? hex)
    {
        if (hex is null || hex.Length != 64)
        {
            return null;
        }
        try
        {
            return Convert.FromHexString(hex);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    public static string ToHex(byte[] hash) => Convert.ToHexStringLower(hash);

    public static string Describe(long simhash) => unchecked((ulong)simhash).ToString("x16", CultureInfo.InvariantCulture);
}
