// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.IO.Hashing;
using System.Text;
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
