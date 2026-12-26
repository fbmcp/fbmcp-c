// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.Core.Homes;

internal sealed record AgencyCount(string Workflow, string Name, int Listings, DateOnly? Day);

/// <summary>What was joined and what people answered. Joined counts the pairs that the matching called the same.</summary>
internal sealed record PairCounts(int Joined, int JoinedOpen, int JoinedSame, int JoinedDifferent, int JoinedUnsure, int PossibleOpen, int Answered, int Refused);

internal sealed record MarketStatus(
    string Market, int Listings, int Homes, int SharedHomes, int OtherListings, IReadOnlyList<AgencyCount> Agencies, PairCounts Pairs, bool Waiting, DateTimeOffset? MatchedAt, string? Note);

/// <summary>Homes online now with one value of the grouping. Prices are of the homes that show one.</summary>
internal sealed record HomeTotal(string Value, int Homes, int Listings, int Priced, double? P25, double? Median, double? P75, double? MedianRate);

internal sealed record HomeTotals(IReadOnlyList<HomeTotal> Items, HomeTotal All);

/// <summary>A home that is online now. Its price and size are the middle ones of its adverts.</summary>
internal sealed record HomeOnline(JsonObject[] Facts, string? Region, double? Price, double? Size);

internal sealed record PairSide(string Workflow, string Agency, string ListingId, DateOnly FirstDay, DateOnly LastDay, bool Online, long Home, JsonObject Facts);

internal sealed record PairView(HomePair Pair, PairSide A, PairSide B);

/// <summary>
/// Reads homes (docs/features/homes.md): each home once, whatever the number of agencies that advertise it. Plots, shops,
/// offices and whole buildings are not homes and are left out.
/// </summary>
internal sealed class HomeQueries(FbmcpDbContext db, HomeService homes)
{
    public static readonly string[] Groupings = ["region", "area", "property_type", "bedrooms"];
    public static readonly string[] Purposes = ["sale", "rent"];

    /// <summary>The lists of pairs: joined by the matching and not checked, possible and not checked, answered, or refused.</summary>
    public static readonly string[] States = ["joined", "possible", "answered", "refused"];

    public async Task<List<MarketStatus>> StatusAsync(CancellationToken ct)
    {
        var result = new List<MarketStatus>();
        foreach (IGrouping<string, Agency> group in (await homes.AgenciesAsync(ct)).GroupBy(a => a.Market, StringComparer.Ordinal))
        {
            HomeMarket market = await MarketAsync(group.Key, ct);
            Dictionary<string, HomeRead> reads = HomeService.Reads(market);
            List<HomeListing> online = await homes.OnlineAsync(market, ct);
            ILookup<string, HomeListing> byWorkflow = online.ToLookup(l => l.Workflow, StringComparer.Ordinal);
            List<HomePair> pairs = await db.HomePairs.AsNoTracking().Where(p => p.Market == group.Key).ToListAsync(ct);
            List<IGrouping<long, HomeListing>> list = Dwellings(online);
            List<HomePair> joined = pairs.FindAll(p => p.JoinedAt is not null);
            int listings = list.Sum(h => h.Count());
            result.Add(new MarketStatus(group.Key, listings, list.Count, list.Count(h => h.Count() > 1), online.Count - listings,
                [.. group.Select(a => new AgencyCount(a.Workflow, a.Name, byWorkflow[a.Workflow].Count(), reads.GetValueOrDefault(a.Workflow)?.Day))],
                new PairCounts(joined.Count, joined.Count(p => p.Answer is null), joined.Count(p => p.Answer == HomeGroups.Same),
                    joined.Count(p => p.Answer == HomeGroups.Different), joined.Count(p => p.Answer == HomeGroups.Unsure),
                    pairs.Count(p => p.Answer is null && p.JoinedAt is null && p.SeenAt == market.MatchedAt), pairs.Count(p => p.Answer is not null), pairs.Count(p => p.Refused)),
                market.Waiting, market.MatchedAt, market.Note));
        }
        return result;
    }

    /// <summary>
    /// The homes for sale or rent that are online now. A home's price is the middle one of its agencies' latest prices; its
    /// place and type are those of the listing that was seen first and says them.
    /// </summary>
    public async Task<HomeTotals> TotalsAsync(string market, string purpose, string groupBy, string? region, CancellationToken ct)
    {
        List<Home> list = [];
        foreach (HomeOnline h in await OnlineAsync(market, purpose, ct))
        {
            if (!string.IsNullOrEmpty(region) && h.Region != region) continue;
            string value = groupBy switch
            {
                "region" => h.Region,
                "area" => First(h.Facts, f => HomeFacts.Text(f, "area")),
                "property_type" => First(h.Facts, HomeFacts.Type),
                _ => First(h.Facts, f => HomeFacts.Number(f, "bedrooms")?.ToString("0", System.Globalization.CultureInfo.InvariantCulture)),
            } ?? "";
            list.Add(new Home(value, h.Facts.Length, h.Price, h.Price / h.Size));
        }
        return new HomeTotals(
            [.. list.GroupBy(h => h.Value, StringComparer.Ordinal).Select(g => Total(g.Key, [.. g])).OrderByDescending(t => t.Homes).ThenBy(t => t.Value, StringComparer.Ordinal)],
            Total("", list));
    }

    /// <summary>The dwellings of a market that are online now for sale or rent, each once, with the facts of its adverts, the one seen first in front.</summary>
    public async Task<List<HomeOnline>> OnlineAsync(string market, string purpose, CancellationToken ct)
    {
        List<HomeOnline> list = [];
        foreach (IGrouping<long, HomeListing> g in Dwellings(await homes.OnlineAsync(await MarketAsync(market, ct), ct)))
        {
            JsonObject[] facts = [.. g.OrderBy(l => l.Number).Select(HomeService.Facts).Where(f => HomeFacts.Text(f, "purpose") == purpose)];
            if (facts.Length == 0) continue;
            list.Add(new HomeOnline(facts, First(facts, f => HomeFacts.Regions(f) is [string main, ..] ? main : null),
                Quantile([.. facts.Select(HomeFacts.Price).OfType<double>()], 0.5), Quantile([.. facts.Select(HomeFacts.Size).OfType<double>()], 0.5)));
        }
        return list;
    }

    /// <summary>The day of a market's latest read; null when nothing was read.</summary>
    public async Task<DateOnly?> LastReadAsync(string market, CancellationToken ct) =>
        HomeService.Reads(await MarketAsync(market, ct)).Values.Select(r => (DateOnly?)r.Day).Max();

    /// <summary>
    /// Pairs to check or already answered. The possible ones come in a fixed mixed order, not the likeliest first: a
    /// person who checks from the top checks a fair sample.
    /// </summary>
    public async Task<(List<PairView> Items, int Total)> PairsAsync(string market, string state, int page, int pageSize, CancellationToken ct)
    {
        IQueryable<HomePair> q = db.HomePairs.AsNoTracking().Where(p => p.Market == market);
        DateTimeOffset? matched = (await MarketAsync(market, ct)).MatchedAt;
        q = state switch
        {
            "joined" => q.Where(p => p.JoinedAt != null && p.Answer == null),
            // Only pairs of the last matching: the others changed or are not online any more, so nobody can check them.
            "possible" => q.Where(p => p.JoinedAt == null && p.Answer == null && p.SeenAt == matched),
            "refused" => q.Where(p => p.Refused),
            _ => q.Where(p => p.Answer != null),
        };
        int total = await q.CountAsync(ct);
        IOrderedQueryable<HomePair> sorted = state switch
        {
            "possible" => q.OrderBy(p => (p.A * 7919 + p.B * 104729) % 1000003).ThenBy(p => p.A),
            "answered" => q.OrderByDescending(p => p.AnsweredAt).ThenBy(p => p.A),
            _ => q.OrderByDescending(p => p.Bits).ThenBy(p => p.A),
        };
        List<HomePair> pairs = await sorted.ThenBy(p => p.B).Skip((Math.Max(1, page) - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return (await ViewsAsync(market, pairs, ct), total);
    }

    public async Task<PairView> ViewAsync(HomePair pair, CancellationToken ct) => (await ViewsAsync(pair.Market, [pair], ct))[0];

    private async Task<List<PairView>> ViewsAsync(string market, List<HomePair> pairs, CancellationToken ct)
    {
        Dictionary<string, HomeRead> reads = HomeService.Reads(await MarketAsync(market, ct));
        Dictionary<string, string> names = (await homes.AgenciesAsync(ct)).ToDictionary(a => a.Workflow, a => a.Name, StringComparer.Ordinal);
        long[] numbers = [.. pairs.SelectMany(p => new[] { p.A, p.B }).Distinct()];
        Dictionary<long, HomeListing> listings = await db.HomeListings.AsNoTracking().Where(l => numbers.Contains(l.Number)).ToDictionaryAsync(l => l.Number, ct);
        PairSide Side(long n)
        {
            HomeListing l = listings[n];
            return new PairSide(l.Workflow, names.GetValueOrDefault(l.Workflow, l.Workflow), l.ListingId, l.FirstDay, l.LastDay,
                reads.GetValueOrDefault(l.Workflow)?.Day == l.LastDay, HomeOf(l), HomeService.Facts(l));
        }
        return [.. pairs.Select(p => new PairView(p, Side(p.A), Side(p.B)))];
    }

    private async Task<HomeMarket> MarketAsync(string id, CancellationToken ct) =>
        await db.HomeMarkets.AsNoTracking().FirstOrDefaultAsync(m => m.Market == id, ct) ?? new HomeMarket { Market = id };

    private static List<IGrouping<long, HomeListing>> Dwellings(List<HomeListing> online) =>
        [.. online.GroupBy(HomeOf).Where(h => h.Any(l => HomeFacts.IsDwelling(HomeService.Facts(l))))];

    private static long HomeOf(HomeListing l) => l.Home ?? l.Number;

    internal static string? First(JsonObject[] facts, Func<JsonObject, string?> read) => facts.Select(read).FirstOrDefault(v => !string.IsNullOrEmpty(v));

    private static HomeTotal Total(string value, List<Home> list)
    {
        double[] prices = [.. list.Select(h => h.Price).OfType<double>()];
        return new HomeTotal(value, list.Count, list.Sum(h => h.Listings), prices.Length, Quantile(prices, 0.25), Quantile(prices, 0.5), Quantile(prices, 0.75),
            Quantile([.. list.Select(h => h.Rate).OfType<double>()], 0.5));
    }

    /// <summary>The quantile, between two numbers when it falls there: the middle of two prices is their mean.</summary>
    internal static double? Quantile(double[] values, double q)
    {
        if (values.Length == 0) return null;
        double[] sorted = [.. values.Order()];
        double at = (sorted.Length - 1) * q;
        int low = (int)Math.Floor(at);
        return low + 1 < sorted.Length ? sorted[low] + ((sorted[low + 1] - sorted[low]) * (at - low)) : sorted[low];
    }

    private sealed record Home(string Value, int Listings, double? Price, double? Rate);
}
