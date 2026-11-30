// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Fbmcp.Api.Core.Runs;

/// <summary>Lenient reads of JSON values that fbmdr or fbmcp-w may write as numbers or strings.</summary>
internal static class JsonValues
{
    public static string? String(JsonNode? n) => n switch
    {
        null => null,
        JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>(),
        JsonValue v when v.GetValueKind() is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => v.ToJsonString(),
        _ => n.ToJsonString(),
    };

    public static long? Long(JsonNode? n)
    {
        if (n is not JsonValue v)
        {
            return null;
        }
        return v.GetValueKind() switch
        {
            JsonValueKind.Number when v.TryGetValue(out long l) => l,
            JsonValueKind.Number when v.TryGetValue(out double d) && d is >= long.MinValue and <= long.MaxValue => (long)d,
            JsonValueKind.String when long.TryParse(v.GetValue<string>(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long s) => s,
            _ => null,
        };
    }

    /// <summary>
    /// A timestamp: epoch seconds, milliseconds, microseconds or nanoseconds (told apart by size), or
    /// an ISO 8601 string (UTC when it has no offset).
    /// </summary>
    public static DateTimeOffset? Time(JsonNode? n)
    {
        if (n is JsonValue v && v.GetValueKind() == JsonValueKind.String)
        {
            string s = v.GetValue<string>();
            if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset t))
            {
                return t;
            }
        }
        long? x = Long(n);
        if (x is not { } e)
        {
            return null;
        }
        long abs = Math.Abs(e);
        long ticks = abs >= 100_000_000_000_000_000 ? e / 100
            : abs >= 100_000_000_000_000 ? e * 10
            : abs >= 100_000_000_000 ? e * TimeSpan.TicksPerMillisecond
            : e * TimeSpan.TicksPerSecond;
        try
        {
            return DateTimeOffset.UnixEpoch.AddTicks(ticks);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    /// <summary>The first property found among <paramref name="names"/> (camelCase and snake_case spellings).</summary>
    public static JsonNode? Get(JsonObject o, params string[] names)
    {
        foreach (string name in names)
        {
            if (o.TryGetPropertyValue(name, out JsonNode? value))
            {
                return value;
            }
        }
        return null;
    }
}
