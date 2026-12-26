// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Reflection;
using System.Text.Json;

namespace Fbmcp.Api.Core.Homes;

/// <summary>An area of a city. Without a position it is in the tables but not on the map.</summary>
/// <param name="Register">The name the city's register uses.</param>
/// <param name="Also">Other names people know it by, and the other spellings of the agencies.</param>
internal sealed record HomePlace(string Id, string Name, string Register, IReadOnlyList<string>? Also = null, double? Lat = null, double? Lon = null);

/// <param name="Credit">Who the data and the map come from: their licences ask for it.</param>
/// <param name="Adverts">The region whose adverts give the prices. Set for a city without a register: its prices are asked, not paid.</param>
/// <param name="Spelling">How names are read: one of <see cref="PlaceNames"/>.</param>
/// <param name="Wide">Names that say too little to be an area.</param>
/// <param name="Outline">The coast as lines of [longitude, latitude].</param>
internal sealed record HomeCity(string Id, string Name, string Currency, string Credit, IReadOnlyList<IReadOnlyList<double[]>> Outline, IReadOnlyList<HomePlace> Places, string? Adverts = null,
    string? Spelling = null, IReadOnlyList<string>? Wide = null, IReadOnlyList<HomeCityPart>? Parts = null);

/// <summary>A part of a city as the agencies name it, and the box it lies in: south, west, north, east.</summary>
internal sealed record HomeCityPart(IReadOnlyList<string> Names, double[] Box);

/// <summary>The areas of the cities, one file per city in <c>Homes/Places</c> (docs/features/homes.md).</summary>
internal static class HomePlaces
{
    private const string Prefix = "places:";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static IReadOnlyList<HomeCity> Cities { get; } = Read();

    public static (HomeCity City, HomePlace Place)? Find(string id)
    {
        foreach (HomeCity city in Cities)
        {
            if (city.Places.FirstOrDefault(p => p.Id == id) is { } place) return (city, place);
        }
        return null;
    }

    /// <summary>
    /// The place an advert means by a name, whatever its spelling. Null for a name the list does not have, and for one that
    /// several places share when the advert's region does not tell them apart: a wrong place is worse than none. A single
    /// place is not checked against the region, because agencies are looser with regions than with names.
    /// </summary>
    public static HomePlace? Named(HomeCity city, string name, string region = "")
    {
        string fold = PlaceNames.Fold(name, city.Spelling);
        if (!Names[city.Id].TryGetValue(fold, out List<HomePlace>? places)) return null;
        // A place's own name comes before the other name of another one.
        if (places.Count > 1 && places.FindAll(p => PlaceNames.Fold(p.Name, city.Spelling) == fold) is [HomePlace own]) return own;
        if (places.Count > 1 && city.Parts?.FirstOrDefault(p => p.Names.Contains(region))?.Box is { } box)
        {
            places = places.FindAll(p => p.Lat >= box[0] && p.Lon >= box[1] && p.Lat <= box[2] && p.Lon <= box[3]);
        }
        return places.Count == 1 ? places[0] : null;
    }

    /// <summary>Whether a name says too little to be an area, such as the city's own.</summary>
    public static bool IsWide(HomeCity city, string name)
    {
        string fold = PlaceNames.Fold(name, city.Spelling);
        return fold.Length == 0 || (city.Wide?.Any(w => PlaceNames.Fold(w, city.Spelling) == fold) ?? false);
    }

    private static readonly Dictionary<string, Dictionary<string, List<HomePlace>>> Names = Cities.ToDictionary(c => c.Id, c =>
    {
        var names = new Dictionary<string, List<HomePlace>>(StringComparer.Ordinal);
        foreach (HomePlace p in c.Places)
        {
            foreach (string name in new[] { p.Name, p.Register }.Concat(p.Also ?? []).Select(n => PlaceNames.Fold(n, c.Spelling)).Distinct())
            {
                if (!names.TryGetValue(name, out List<HomePlace>? list)) names[name] = list = [];
                list.Add(p);
            }
        }
        return names;
    }, StringComparer.Ordinal);

    private static List<HomeCity> Read()
    {
        Assembly assembly = typeof(HomePlaces).Assembly;
        var cities = new List<HomeCity>();
        foreach (string name in assembly.GetManifestResourceNames().Where(n => n.StartsWith(Prefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            using Stream file = assembly.GetManifestResourceStream(name)!;
            cities.Add(JsonSerializer.Deserialize<HomeCity>(file, Json)!);
        }
        return cities;
    }
}
