// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;

namespace Fbmcp.Api.Core.Homes;

/// <summary>
/// What homes are offered for by area, in the cities without a register (docs/features/homes.md). Each home counts once,
/// whatever the number of agencies. These are asking prices: they are never mixed with the paid prices of
/// <see cref="AreaPriceQueries"/>, only answered in the same shape.
/// </summary>
internal sealed class AskingPriceQueries(HomeQueries homes)
{
    /// <summary>The row of the homes whose advert names no area. It has a count and no figures.</summary>
    public const string Elsewhere = "Other areas";

    /// <summary>One odd advert moves an asking price more than a sale moves a register's, so an area needs more homes.</summary>
    public const int Fewest = 10;

    private const double SizeBand = 0.2;

    private static readonly HashSet<string> Apartments = new(StringComparer.Ordinal) { "apartment", "studio", "loft", "penthouse", "duplex" };

    private sealed record Offer(HomePlace? Place, string? Area, string? Type, int? Bedrooms, double? Price, double? Size);

    /// <summary>What an area's adverts can say: sales for the map. Rents are too few by area, and only stand beside a home.</summary>
    public async Task<bool> AnyAsync(HomeCity city, CancellationToken ct) => await homes.LastReadAsync(city.Currency, ct) is not null;

    /// <summary>Every area with the homes offered now, the one with the most first.</summary>
    public async Task<AreaPrices> AreasAsync(HomeCity city, string kind, string? type, int? bedrooms, CancellationToken ct)
    {
        DateOnly? day = await homes.LastReadAsync(city.Currency, ct);
        // An area that is not in the list shows under its own name, only without a place on the map.
        IEnumerable<IGrouping<string?, Offer>> groups = (await OffersAsync(city, kind, ct))
            .Where(o => (type is null || o.Type == type) && (bedrooms is null || o.Bedrooms == bedrooms)).GroupBy(o => o.Place?.Id ?? (o.Area is null ? null : PlaceNames.Fold(o.Area, city.Spelling)));
        return new AreaPrices(city, day, day, [.. groups.Select(g => Area([.. g])).OrderByDescending(a => a.Homes).ThenBy(a => a.Name, StringComparer.Ordinal)]);
    }

    /// <summary>What homes like this one are offered for now, from the closest group that has enough of them, as for paid prices.</summary>
    public async Task<HomeComparison> CompareAsync(HomeCity city, HomePlace place, string type, int? bedrooms, double? size, CancellationToken ct)
    {
        if (await homes.LastReadAsync(city.Currency, ct) is not { } day) return new HomeComparison(city, place, null, null, null);
        return new HomeComparison(city, place, Similar(await OffersAsync(city, AreaPriceQueries.Sale, ct)), Similar(await OffersAsync(city, AreaPriceQueries.Rent, ct)), null);

        SimilarHomes? Similar(List<Offer> all)
        {
            List<Offer> any = all.FindAll(o => o.Type == type && o.Price is not null), rooms = bedrooms is null ? any : any.FindAll(o => o.Bedrooms == bedrooms);
            bool Here(Offer o) => o.Place?.Id == place.Id;
            var groups = new List<(string Level, List<Offer> Offers)>();
            if (size is { } s) groups.Add(("size", rooms.FindAll(o => Here(o) && o.Size >= s * (1 - SizeBand) && o.Size <= s * (1 + SizeBand))));
            if (bedrooms is not null) groups.Add(("bedrooms", rooms.FindAll(Here)));
            groups.Add(("type", any.FindAll(Here)));
            groups.Add(("city", rooms));
            foreach ((string level, List<Offer> offers) in groups)
            {
                if (offers.Count < Fewest) continue;
                double[] prices = Prices(offers), rates = Rates(offers);
                return new SimilarHomes(level, offers.Count, Q(prices, 0.25), Q(prices, 0.5), Q(prices, 0.75), Q(rates, 0.25), Q(rates, 0.5), Q(rates, 0.75), day, day);
            }
            return null;
        }
    }

    private static AreaPrice Area(List<Offer> offers)
    {
        HomePlace? place = offers[0].Place;
        // Of several spellings the one most adverts use.
        string? name = place?.Name ?? offers.GroupBy(o => o.Area).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).First().Key;
        double[] prices = name is null ? [] : Prices(offers), rates = name is null ? [] : Rates(offers);
        return new AreaPrice(place, name ?? Elsewhere, offers.Count, prices.Length >= Fewest ? Q(prices, 0.5) : null, rates.Length >= Fewest ? Q(rates, 0.5) : null, null);
    }

    private async Task<List<Offer>> OffersAsync(HomeCity city, string kind, CancellationToken ct)
    {
        var list = new List<Offer>();
        foreach (HomeOnline h in await homes.OnlineAsync(city.Currency, kind, ct))
        {
            if (h.Region != city.Adverts) continue;
            // A rent for a week is a holiday let.
            bool rent = kind == AreaPriceQueries.Rent;
            if (rent && HomeQueries.First(h.Facts, f => HomeFacts.Text(f, "rental_period")) is { } period && !period.Equals("Monthly", StringComparison.OrdinalIgnoreCase)) continue;
            string? type = HomeQueries.First(h.Facts, HomeFacts.Type);
            (HomePlace? place, string? area) = PlaceOf(city, h.Facts);
            list.Add(new Offer(place, area, type is null ? null : Apartments.Contains(type) ? "apartment" : "house",
                // Agencies give a studio one bedroom or none.
                type == "studio" ? 0 : (int?)h.Facts.Select(f => HomeFacts.Number(f, "bedrooms")).FirstOrDefault(n => n is not null),
                rent ? h.Price * 12 : h.Price, h.Size));
        }
        return list;
    }

    /// <summary>
    /// The area, or the neighbourhood when an agency's area is too wide to be one ("Athens"). Without a place in the list
    /// the name the agency gives.
    /// </summary>
    private static (HomePlace? Place, string? Area) PlaceOf(HomeCity city, JsonObject[] facts)
    {
        string? other = null;
        foreach (JsonObject f in facts)
        {
            foreach (string name in new[] { HomeFacts.Text(f, "area"), HomeFacts.Text(f, "neighbourhood") })
            {
                if (HomePlaces.IsWide(city, name)) continue;
                if (HomePlaces.Named(city, name, HomeFacts.Text(f, "region")) is { } place) return (place, null);
                other ??= name;
            }
        }
        return (null, other);
    }

    private static double[] Prices(List<Offer> offers) => [.. offers.Select(o => o.Price).OfType<double>()];

    private static double[] Rates(List<Offer> offers) => [.. offers.Select(o => o.Price / o.Size).OfType<double>()];

    private static double? Q(double[] values, double q) => HomeQueries.Quantile(values, q);
}
