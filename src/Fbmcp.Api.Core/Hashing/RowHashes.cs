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

    private const int Utf8StackLimit = 1024;
    private const int CharStackLimit = 512;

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
        JsonElement attrs, string file, string raw, string terminal,
        StringBuilder? sb = null, StringBuilder? valueSb = null, List<(string Key, string MaskedValue)>? propsScratch = null,
        int maxLength = 2000)
    {
        sb ??= new StringBuilder(512);
        sb.Clear();

        AppendTerminalAndFile(sb, terminal, file);

        if (attrs.ValueKind == JsonValueKind.Object)
        {
            valueSb ??= new StringBuilder(128);
            propsScratch ??= new List<(string Key, string MaskedValue)>(8);
            propsScratch.Clear();

            bool sorted = true;
            string? prevKey = null;
            foreach (JsonProperty p in attrs.EnumerateObject())
            {
                string key = p.Name;
                if (prevKey is not null && string.CompareOrdinal(prevKey, key) > 0)
                {
                    sorted = false;
                }
                prevKey = key;

                if (p.Value.ValueKind == JsonValueKind.Array)
                {
                    valueSb.Clear();
                    int itemCount = 0;
                    foreach (JsonElement item in p.Value.EnumerateArray())
                    {
                        if (itemCount > 0)
                        {
                            valueSb.Append(", ");
                        }
                        AppendMaskedElement(item, valueSb);
                        itemCount++;
                    }
                    if (itemCount > 0)
                    {
                        propsScratch.Add((key, valueSb.ToString()));
                    }
                }
                else
                {
                    valueSb.Clear();
                    AppendMaskedElement(p.Value, valueSb);
                    propsScratch.Add((key, valueSb.ToString()));
                }
            }

            if (!sorted && propsScratch.Count > 1)
            {
                propsScratch.Sort(static (a, b) => string.CompareOrdinal(a.Key, b.Key));
            }

            for (int i = 0; i < propsScratch.Count; i++)
            {
                AppendSeparatorIfNeeded(sb);
                sb.Append(propsScratch[i].Key).Append(": ").Append(propsScratch[i].MaskedValue);
            }
        }

        AppendSeparatorIfNeeded(sb);
        Masker.AppendMasked(raw, sb);
        return sb.Length <= maxLength ? sb.ToString() : sb.ToString(0, maxLength);
    }

    /// <summary>
    /// Validates <paramref name="attrsJson"/> and builds the embedding text in one pass using a zero-allocation
    /// <see cref="Utf8JsonReader"/>, producing byte-for-byte identical output to <see cref="EmbeddingText(RowEvent, int)"/>.
    /// Returns false when <paramref name="attrsJson"/> is malformed JSON.
    /// </summary>
    public static bool TryEmbeddingTextFromAttrsJson(
        string? attrsJson, string file, string raw, string terminal,
        StringBuilder sb, List<(string Key, string MaskedValue)> propsScratch, StringBuilder valueScratch,
        out string text, out bool attrsIsObject, int maxLength = 2000)
    {
        if (string.IsNullOrEmpty(attrsJson))
        {
            attrsIsObject = false;
            sb.Clear();
            AppendTerminalAndFile(sb, terminal, file);
            AppendSeparatorIfNeeded(sb);
            Masker.AppendMasked(raw, sb);
            text = sb.Length <= maxLength ? sb.ToString() : sb.ToString(0, maxLength);
            return true;
        }

        if (attrsJson == "{}")
        {
            attrsIsObject = true;
            sb.Clear();
            AppendTerminalAndFile(sb, terminal, file);
            AppendSeparatorIfNeeded(sb);
            Masker.AppendMasked(raw, sb);
            text = sb.Length <= maxLength ? sb.ToString() : sb.ToString(0, maxLength);
            return true;
        }

        int maxUtf8 = Encoding.UTF8.GetMaxByteCount(attrsJson.Length);
        byte[]? rented = null;
        Span<byte> utf8Buf = maxUtf8 <= Utf8StackLimit
            ? stackalloc byte[Utf8StackLimit]
            : (rented = ArrayPool<byte>.Shared.Rent(maxUtf8));

        try
        {
            int written = Encoding.UTF8.GetBytes(attrsJson.AsSpan(), utf8Buf);
            ReadOnlySpan<byte> utf8 = utf8Buf[..written];
            return TryBuildFromAttrsUtf8(utf8, file, raw, terminal, sb, propsScratch, valueScratch, out text, out attrsIsObject, maxLength);
        }
        catch (JsonException)
        {
            text = "";
            attrsIsObject = false;
            return false;
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    /// <summary>Convenience wrapper over <see cref="TryEmbeddingTextFromAttrsJson"/>; returns null on invalid JSON.</summary>
    public static string? EmbeddingTextFromAttrsJson(
        string? attrsJson, string file, string raw, string terminal, int maxLength = 2000)
    {
        var sb = new StringBuilder(512);
        var valueSb = new StringBuilder(128);
        var props = new List<(string Key, string MaskedValue)>(8);
        return TryEmbeddingTextFromAttrsJson(attrsJson, file, raw, terminal, sb, props, valueSb, out string text, out _, maxLength)
            ? text
            : null;
    }

    private static bool TryBuildFromAttrsUtf8(
        ReadOnlySpan<byte> utf8, string file, string raw, string terminal,
        StringBuilder sb, List<(string Key, string MaskedValue)> propsScratch, StringBuilder valueScratch,
        out string text, out bool attrsIsObject, int maxLength)
    {
        var reader = new Utf8JsonReader(utf8);
        if (!reader.Read())
        {
            text = "";
            attrsIsObject = false;
            return false;
        }

        if (reader.TokenType != JsonTokenType.StartObject)
        {
            // Non-object valid JSON (null, array, primitive) is treated as "{}" after full syntax validation.
            if (reader.TokenType == JsonTokenType.StartArray)
            {
                reader.Skip();
            }
            if (reader.Read())
            {
                text = "";
                attrsIsObject = false;
                return false;
            }
            attrsIsObject = false;
            sb.Clear();
            AppendTerminalAndFile(sb, terminal, file);
            AppendSeparatorIfNeeded(sb);
            Masker.AppendMasked(raw, sb);
            text = sb.Length <= maxLength ? sb.ToString() : sb.ToString(0, maxLength);
            return true;
        }

        attrsIsObject = true;

        // Fast path: stream directly into sb while keys arrive in ascending ordinal order.
        sb.Clear();
        AppendTerminalAndFile(sb, terminal, file);
        string? prevKey = null;
        bool needSort = false;

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            string key = reader.GetString()!;
            if (prevKey is not null && string.CompareOrdinal(prevKey, key) > 0)
            {
                needSort = true;
                break;
            }
            prevKey = key;

            if (!reader.Read())
            {
                text = "";
                attrsIsObject = false;
                return false;
            }

            if (reader.TokenType == JsonTokenType.StartArray)
            {
                int itemCount = 0;
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    if (itemCount == 0)
                    {
                        AppendSeparatorIfNeeded(sb);
                        sb.Append(key).Append(": ");
                    }
                    else
                    {
                        sb.Append(", ");
                    }
                    AppendMaskedJsonValue(ref reader, utf8, sb);
                    itemCount++;
                }
            }
            else
            {
                AppendSeparatorIfNeeded(sb);
                sb.Append(key).Append(": ");
                AppendMaskedJsonValue(ref reader, utf8, sb);
            }
        }

        if (!needSort)
        {
            if (reader.TokenType != JsonTokenType.EndObject || reader.Read())
            {
                text = "";
                attrsIsObject = false;
                return false;
            }
            AppendSeparatorIfNeeded(sb);
            Masker.AppendMasked(raw, sb);
            text = sb.Length <= maxLength ? sb.ToString() : sb.ToString(0, maxLength);
            return true;
        }

        // Unsorted keys fallback: re-read into reusable scratch list, sort by ordinal key, then emit.
        propsScratch.Clear();
        var sortReader = new Utf8JsonReader(utf8);
        if (!sortReader.Read() || sortReader.TokenType != JsonTokenType.StartObject)
        {
            text = "";
            attrsIsObject = false;
            return false;
        }

        while (sortReader.Read() && sortReader.TokenType != JsonTokenType.EndObject)
        {
            string key = sortReader.GetString()!;
            if (!sortReader.Read())
            {
                text = "";
                attrsIsObject = false;
                return false;
            }

            if (sortReader.TokenType == JsonTokenType.StartArray)
            {
                valueScratch.Clear();
                int itemCount = 0;
                while (sortReader.Read() && sortReader.TokenType != JsonTokenType.EndArray)
                {
                    if (itemCount > 0)
                    {
                        valueScratch.Append(", ");
                    }
                    AppendMaskedJsonValue(ref sortReader, utf8, valueScratch);
                    itemCount++;
                }
                if (itemCount > 0)
                {
                    propsScratch.Add((key, valueScratch.ToString()));
                }
            }
            else
            {
                valueScratch.Clear();
                AppendMaskedJsonValue(ref sortReader, utf8, valueScratch);
                propsScratch.Add((key, valueScratch.ToString()));
            }
        }

        if (sortReader.TokenType != JsonTokenType.EndObject || sortReader.Read())
        {
            text = "";
            attrsIsObject = false;
            return false;
        }

        if (propsScratch.Count > 1)
        {
            propsScratch.Sort(static (a, b) => string.CompareOrdinal(a.Key, b.Key));
        }

        sb.Clear();
        AppendTerminalAndFile(sb, terminal, file);
        for (int i = 0; i < propsScratch.Count; i++)
        {
            AppendSeparatorIfNeeded(sb);
            sb.Append(propsScratch[i].Key).Append(": ").Append(propsScratch[i].MaskedValue);
        }
        AppendSeparatorIfNeeded(sb);
        Masker.AppendMasked(raw, sb);
        text = sb.Length <= maxLength ? sb.ToString() : sb.ToString(0, maxLength);
        return true;
    }

    private static void AppendMaskedJsonValue(ref Utf8JsonReader reader, ReadOnlySpan<byte> utf8, StringBuilder dst)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Null:
                return;
            case JsonTokenType.True:
                dst.Append("true");
                return;
            case JsonTokenType.False:
                dst.Append("false");
                return;
            case JsonTokenType.String:
                if (!reader.ValueIsEscaped && !reader.HasValueSequence && reader.ValueSpan.Length <= CharStackLimit)
                {
                    Span<char> chars = stackalloc char[CharStackLimit];
                    int n = Encoding.UTF8.GetChars(reader.ValueSpan, chars);
                    Masker.AppendMasked(chars[..n], dst);
                }
                else
                {
                    string s = reader.GetString() ?? "";
                    Masker.AppendMasked(s, dst);
                }
                return;
            case JsonTokenType.Number:
                ReadOnlySpan<byte> numBytes = reader.ValueSpan;
                if (numBytes.Length <= 64)
                {
                    Span<char> chars = stackalloc char[64];
                    for (int i = 0; i < numBytes.Length; i++)
                    {
                        chars[i] = (char)numBytes[i];
                    }
                    Masker.AppendMasked(chars[..numBytes.Length], dst);
                }
                else
                {
                    Masker.AppendMasked(Encoding.UTF8.GetString(numBytes), dst);
                }
                return;
            case JsonTokenType.StartObject:
            case JsonTokenType.StartArray:
                int start = (int)reader.TokenStartIndex;
                reader.Skip();
                int end = (int)reader.BytesConsumed;
                string normalized = JsonNode.Parse(utf8[start..end])!.ToJsonString();
                Masker.AppendMasked(normalized, dst);
                return;
            default:
                throw new JsonException($"Unexpected JSON token {reader.TokenType}.");
        }
    }

    private static void AppendMaskedElement(JsonElement v, StringBuilder dst)
    {
        switch (v.ValueKind)
        {
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                return;
            case JsonValueKind.True:
                dst.Append("true");
                return;
            case JsonValueKind.False:
                dst.Append("false");
                return;
            case JsonValueKind.String:
                Masker.AppendMasked(v.GetString() ?? "", dst);
                return;
            case JsonValueKind.Object:
            case JsonValueKind.Array:
                string normalized = JsonNode.Parse(v.GetRawText())!.ToJsonString();
                Masker.AppendMasked(normalized, dst);
                return;
            default:
                Masker.AppendMasked(v.GetRawText(), dst);
                return;
        }
    }

    private static void AppendTerminalAndFile(StringBuilder sb, string terminal, string file)
    {
        if (terminal.Length > 0)
        {
            sb.Append("terminal: ").Append(terminal);
        }
        ReadOnlySpan<char> name = FileNameSpan(file);
        if (name.Length > 0)
        {
            AppendSeparatorIfNeeded(sb);
            sb.Append("file: ").Append(name);
        }
    }

    private static void AppendSeparatorIfNeeded(StringBuilder sb)
    {
        if (sb.Length > 0)
        {
            sb.Append(" | ");
        }
    }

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

    private static ReadOnlySpan<char> FileNameSpan(string path)
    {
        int i = path.AsSpan().LastIndexOfAny('/', '\\');
        return i < 0 ? path.AsSpan() : path.AsSpan(i + 1);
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
