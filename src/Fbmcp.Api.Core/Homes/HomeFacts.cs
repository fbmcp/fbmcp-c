// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Fbmcp.Api.Core.Homes;

/// <summary>
/// What an advert of a home says, in the same words and numbers for every agency. A fact the
/// agency does not publish is missing, never guessed.
/// </summary>
internal static partial class HomeFacts
{
    /// <summary>The row's attributes that are kept with a listing: the ones the matching, the totals and the pairs of the API use.</summary>
    public static readonly IReadOnlyList<string> Kept =
    [
        "purpose", "property_type", "region", "area", "neighbourhood", "city", "building", "bedrooms", "bathrooms", "size_sqm", "size_sqft",
        "price_eur", "price_aed", "rental_period", "condition", "completion", "floor", "year_built", "renovation_year", "energy_class", "furnishing",
        "heating", "heating_system", "orientation", "position", "balcony_sqm", "balcony_sqft", "url",
    ];

    /// <summary>The words of the agencies for one type. An empty word says nothing about the type.</summary>
    private static readonly Dictionary<string, string> Types = new(StringComparer.OrdinalIgnoreCase)
    {
        ["studio apartment"] = "studio",
        ["detached house"] = "house",
        ["villa"] = "house",
        ["building plot"] = "plot",
        ["land parcel"] = "plot",
        ["agricultural"] = "plot",
        ["agricultural land"] = "plot",
        ["land"] = "plot",
        ["retail store"] = "shop",
        ["storage space"] = "storage",
        ["warehouse"] = "storage",
        ["residential complex"] = "building",
        ["apartment complex"] = "building",
        ["residential building"] = "building",
        ["commercial building"] = "building",
        ["hotel / hospitality"] = "hotel",
        ["residential villa"] = "house",
        ["residential land"] = "plot",
        ["office space"] = "office",
        ["retail"] = "shop",
        ["property"] = "",
        ["residential"] = "",
        ["commercial"] = "",
        ["business"] = "",
        ["άλλο"] = "",
        ["other"] = "",
    };

    private static readonly HashSet<string> Dwellings =
        new(StringComparer.Ordinal) { "apartment", "house", "maisonette", "studio", "loft", "townhouse", "penthouse", "duplex" };

    private static readonly string[] EnergyClasses = ["G", "F", "E", "D", "C", "B", "B+", "A", "A+"];

    public static string Text(JsonObject facts, string name) =>
        facts[name] is JsonValue v && v.TryGetValue(out string? s) ? s.Trim() : "";

    /// <summary>The first number in the text, or null.</summary>
    public static double? Number(string text) =>
        Digits().Match(text) is { Success: true } m && double.TryParse(m.Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double n) ? n : null;

    public static double? Number(JsonObject facts, string name) => Number(Text(facts, name));

    /// <summary>The asking price; 1 and less mean "ask us".</summary>
    public static double? Price(JsonObject facts) => (Number(facts, "price_eur") ?? Number(facts, "price_aed")) is > 1 and { } p ? p : null;

    public static double? Size(JsonObject facts) => (Number(facts, "size_sqm") ?? Number(facts, "size_sqft")) is > 0 and { } s ? s : null;

    public static string? Type(JsonObject facts)
    {
        string type = Text(facts, "property_type").ToLowerInvariant();
        type = Types.GetValueOrDefault(type, type);
        return type.Length == 0 ? null : type;
    }

    /// <summary>
    /// True for a place to live in: not a plot, a shop, an office or a whole building. An advert that names no type is one
    /// when it is called residential or has bedrooms.
    /// </summary>
    public static bool IsDwelling(JsonObject facts)
    {
        if (Type(facts) is { } type) return Dwellings.Contains(type);
        string word = Text(facts, "property_type").ToLowerInvariant();
        return word == "residential" || (word is not ("commercial" or "business") && Number(facts, "bedrooms") > 0);
    }

    /// <summary>The energy class as a step from G (0) to A+ (8).</summary>
    public static double? Energy(JsonObject facts) => Array.IndexOf(EnergyClasses, Text(facts, "energy_class")) is >= 0 and var i ? i : null;

    /// <summary>The floor as a number: 0 is the ground floor, 0.5 a mezzanine, -0.5 a semi-basement, 1.2 a raised first floor.</summary>
    public static double? Floor(JsonObject facts)
    {
        string floor = Text(facts, "floor").ToLowerInvariant();
        if (floor.Contains("basement", StringComparison.Ordinal)) return floor.Contains("semi", StringComparison.Ordinal) ? -0.5 : -1;
        if (floor == "ground floor") return 0;
        if (floor is "ground floor elevated" or "raised ground floor") return 0.3;
        if (floor.Contains("mezz", StringComparison.Ordinal)) return 0.5;
        return Number(floor) is { } n ? n + (floor.Contains("raised", StringComparison.Ordinal) ? 0.2 : 0) : null;
    }

    /// <summary>
    /// The parts of Greece a listing may be in, the likeliest first. Agencies cut the country differently, so a wide or
    /// border region names several. An Emirates listing has its city.
    /// </summary>
    public static IReadOnlyList<string> Regions(JsonObject facts)
    {
        string region = Text(facts, "region"), area = Text(facts, "area"), city = Text(facts, "city");
        if (region.Length == 0) return city.Length > 0 ? [city] : [];
        List<string> parts =
            region.Contains("Thessaloniki", StringComparison.Ordinal) ? ["Thessaloniki"]
            : Attica().IsMatch(region) ? ["Attica"]
            : Chalkidiki().IsMatch(region) ? ["Chalkidiki"]
            : region.Contains("Pelopon", StringComparison.Ordinal) ? ["Peloponnese"]
            : region is "Macedonia" or "Central Macedonia" ? ["Mainland", "Thessaloniki", "Chalkidiki"]
            : region.Contains("Central Greece", StringComparison.Ordinal) ? ["Mainland", "Islands"]
            : Mainland().IsMatch(region) ? ["Mainland"]
            : ["Islands"];
        if (region.Contains("Saronic", StringComparison.Ordinal)
            || area is "Kythira" or "Trizina" or "Aegina" or "Troizina" or "Saronikos" or "Poros")
        {
            parts.AddRange(["Attica", "Peloponnese", "Islands"]);
        }
        return [.. parts.Distinct(StringComparer.Ordinal)];
    }

    [GeneratedRegex(@"[0-9]+(\.[0-9]+)?")]
    private static partial Regex Digits();

    [GeneratedRegex("Athens|Attica|Suburbs$|Piraeus")]
    private static partial Regex Attica();

    [GeneratedRegex("[CH]h?alkidiki")]
    private static partial Regex Chalkidiki();

    [GeneratedRegex("Mainland|Thessaly|Epirus|West|East|Serres|Pieria|Kavala|Larissa|Florina|Phthiotis")]
    private static partial Regex Mainland();
}
