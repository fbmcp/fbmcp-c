// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Nodes;

namespace Fbmcp.Api.Core.Rules;

/// <summary>
/// A duration histogram from which percentiles are read within 1%, merged by adding counts (docs/features/rules.md).
/// Bucket <c>i</c> holds whole milliseconds <c>ms</c> with <c>floor(ln(ms) / ln(1.02)) == i</c>; durations under 1 ms
/// are bucket -1. JSON: <c>{"b":[index,…],"n":[count,…]}</c>, indexes ascending. fbmcp-w has its own copy
/// (<c>DurationSketch</c>); both pass the same golden vectors.
/// </summary>
internal sealed class RuleSketch
{
    public const double Gamma = 1.02;
    public const int ZeroBucket = -1;

    /// <summary>Indexes past this are refused: 1.02^2000 ms is far beyond any duration.</summary>
    public const int MaxBucket = 2000;

    private static readonly double LogGamma = Math.Log(Gamma);
    private readonly SortedDictionary<int, long> _buckets = [];

    public long Count { get; private set; }

    public bool IsEmpty => Count == 0;

    public static int Bucket(long ms) => ms < 1 ? ZeroBucket : (int)Math.Floor(Math.Log(ms) / LogGamma);

    /// <summary>The value a bucket stands for: 0 for the zero bucket, else <c>2γ^(i+1) / (γ + 1)</c>.</summary>
    public static double Value(int bucket) => bucket == ZeroBucket ? 0 : 2 * Math.Pow(Gamma, bucket + 1) / (Gamma + 1);

    public void Add(long ms) => Add(Bucket(ms), 1);

    public void Add(int bucket, long count)
    {
        if (count <= 0) return;
        _buckets[bucket] = _buckets.GetValueOrDefault(bucket) + count;
        Count += count;
    }

    public void Merge(RuleSketch other)
    {
        foreach ((int b, long n) in other._buckets) Add(b, n);
    }

    /// <summary>The value of the bucket holding rank <c>ceil(q × count)</c> (at least 1); null when empty.</summary>
    public double? Quantile(double q)
    {
        if (Count == 0) return null;
        long rank = Math.Max(1, (long)Math.Ceiling(q * Count));
        long seen = 0;
        foreach ((int b, long n) in _buckets)
        {
            seen += n;
            if (seen >= rank) return Value(b);
        }
        return Value(_buckets.Keys.Last());
    }

    /// <summary>A percentile in whole milliseconds, kept inside the exact <paramref name="min"/> and <paramref name="max"/>.</summary>
    public long? Percentile(double q, long min, long max) =>
        Quantile(q) is { } v ? Math.Clamp((long)Math.Round(v), min, max) : null;

    public IEnumerable<KeyValuePair<int, long>> Buckets => _buckets;

    public string ToJson()
    {
        var o = new JsonObject
        {
            ["b"] = new JsonArray([.. _buckets.Keys.Select(k => (JsonNode)k)]),
            ["n"] = new JsonArray([.. _buckets.Values.Select(v => (JsonNode)v)]),
        };
        return o.ToJsonString();
    }

    /// <summary>A sketch from its JSON (a string or an object); null when it is not a valid sketch.</summary>
    public static RuleSketch? Parse(JsonNode? node)
    {
        try
        {
            if (node is JsonValue v && v.GetValueKind() == JsonValueKind.String) node = JsonNode.Parse(v.GetValue<string>());
            if (node is not JsonObject o || o["b"] is not JsonArray b || o["n"] is not JsonArray n || b.Count != n.Count) return null;
            var sketch = new RuleSketch();
            for (int i = 0; i < b.Count; i++)
            {
                int bucket = b[i]!.GetValue<int>();
                long count = n[i]!.GetValue<long>();
                if (bucket is < ZeroBucket or > MaxBucket || count < 0) return null;
                sketch.Add(bucket, count);
            }
            return sketch;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or NullReferenceException)
        {
            return null;
        }
    }

    public static RuleSketch? ParseText(string? json) => json is null ? null : Parse(JsonValue.Create(json));
}

/// <summary>Rule names: lower-case letters, digits, '_' and '-', at most 64, starting with a letter (fbmcp-w's rule).</summary>
internal static partial class RuleNames
{
    [System.Text.RegularExpressions.GeneratedRegex("^[a-z][a-z0-9_-]{0,63}$")]
    private static partial System.Text.RegularExpressions.Regex Pattern();

    public static bool IsValid(string? name) => name is not null && Pattern().IsMatch(name);
}
