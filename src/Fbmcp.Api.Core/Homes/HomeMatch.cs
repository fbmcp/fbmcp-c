// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;

namespace Fbmcp.Api.Core.Homes;

/// <summary>One listing as the matching sees it.</summary>
internal sealed record HomeRecord(long Number, string Source, JsonObject Facts);

/// <summary>One pair as fbmcp-ml scored it.</summary>
internal sealed record ScoredPair(long A, long B, bool Same, double Probability, double Bits, string? Caution, string Reasons);

/// <summary>
/// The question to fbmcp-ml (<c>/v1/matching/link</c>) and its answer. The words are real estate's, so they are here;
/// the method is general and stays there. The settings are the standard for homes in fbmcp-ml's README.
/// </summary>
internal static class HomeMatch
{
    /// <summary>
    /// A home counts as the same only when these are equal. From <see cref="TwinYear"/> on, or without a year, it never
    /// does: the flats of a new building look identical on paper.
    /// </summary>
    private static readonly string[] MustAgree = ["size", "price", "floor", "year", "bathrooms", "energy"];

    private const int TwinYear = 2015;

    public static JsonObject Request(IEnumerable<HomeRecord> records, JsonNode? model)
    {
        var body = new JsonObject
        {
            ["records"] = new JsonArray([.. records.Select(r => (JsonNode)new JsonObject
            {
                ["id"] = r.Number.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["source"] = r.Source,
                ["values"] = Values(r.Facts),
            })]),
            ["fields"] = new JsonArray(
                Field("place", "text", [0.75, 0.45, 0.2], rare: true),
                Field("size", "number", [0, 0.01, 0.03], relative: true, rare: true),
                Field("price", "number", [0, 0.02, 0.05, 0.1], relative: true),
                Field("bedrooms", "number", [0, 1]),
                Field("floor", "number", [0, 0.5, 1], rare: true),
                Field("year", "number", [0, 1, 3], rare: true),
                Field("type", "category", null),
                Field("energy", "number", [0, 1, 2]),
                Field("bathrooms", "number", [0])),
            ["block"] = new JsonObject { ["equal"] = new JsonArray("purpose", "region"), ["near"] = "size", ["near_tolerance"] = 0.05 },
            ["same_probability"] = 0.98,
            ["must_agree"] = new JsonArray([.. MustAgree.Select(m => (JsonNode)m)]),
            ["twins"] = new JsonObject { ["field"] = "year", ["at_least"] = TwinYear },
        };
        if (model is not null) body["model"] = model.DeepClone();
        return body;
    }

    /// <summary>True when the listing says enough to be the same as another one.</summary>
    public static bool IsComparable(JsonObject facts) =>
        HomeFacts.Number(facts, "year_built") is < TwinYear && HomeFacts.Size(facts) is not null && HomeFacts.Price(facts) is not null;

    /// <summary>The scored pairs of two agencies. Two adverts of one agency are its own business and are left out.</summary>
    public static List<ScoredPair> Pairs(JsonNode answer, IReadOnlyDictionary<long, string> sources)
    {
        var pairs = new List<ScoredPair>();
        foreach (JsonNode? p in answer["pairs"]?.AsArray() ?? [])
        {
            long a = Id(p!["a"]!), b = Id(p["b"]!);
            if (!sources.TryGetValue(a, out string? x) || !sources.TryGetValue(b, out string? y) || x == y) continue;
            pairs.Add(new ScoredPair(Math.Min(a, b), Math.Max(a, b), p["decision"]!.GetValue<string>() == "same",
                p["probability"]!.GetValue<double>(), p["bits"]!.GetValue<double>(), p["caution"]?.GetValue<string>(), p["reasons"]!.ToJsonString()));
        }
        return pairs;
    }

    private static long Id(JsonNode node) => long.Parse(node.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture);

    private static JsonObject Values(JsonObject facts)
    {
        string place = (HomeFacts.Text(facts, "area") + " " + HomeFacts.Text(facts, "neighbourhood")).Trim();
        return new JsonObject
        {
            ["purpose"] = HomeFacts.Text(facts, "purpose"),
            ["region"] = new JsonArray([.. HomeFacts.Regions(facts).Select(r => (JsonNode)r)]),
            ["place"] = place.Length > 0 ? place : null,
            ["size"] = HomeFacts.Size(facts),
            ["price"] = HomeFacts.Price(facts),
            ["bedrooms"] = HomeFacts.Number(facts, "bedrooms"),
            ["floor"] = HomeFacts.Floor(facts),
            ["year"] = HomeFacts.Number(facts, "year_built"),
            ["type"] = HomeFacts.Type(facts),
            ["energy"] = HomeFacts.Energy(facts),
            ["bathrooms"] = HomeFacts.Number(facts, "bathrooms"),
        };
    }

    private static JsonObject Field(string name, string kind, double[]? levels, bool relative = false, bool rare = false)
    {
        var f = new JsonObject { ["name"] = name, ["kind"] = kind, ["relative"] = relative, ["rare_values"] = rare };
        if (levels is not null) f["levels"] = new JsonArray([.. levels.Select(l => (JsonNode)l)]);
        return f;
    }
}
