// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fbmcp.Api.Core.Configs;
using Fbmcp.Api.Core.Query;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.Core.Homes;

/// <summary>A field and the values of it that count.</summary>
internal sealed record FieldValues(string Field, IReadOnlyList<string> Values);

/// <summary>A field and the register's word for each of ours.</summary>
internal sealed record FieldWords(string Field, IReadOnlyDictionary<string, string> Values);

/// <summary>
/// How a register of sales or rents says what a home is: the slot <c>dataset.dashboard.slots.homes</c> of its workflow.
/// Sizes are in square metres. A rent's price is for a year.
/// </summary>
/// <param name="Rate">The price per square metre; without it the rate is the middle price over the middle size, because a register has a few absurd sizes that would spoil a sum.</param>
/// <param name="Where">What a row must say to be one home on the open market.</param>
internal sealed record HomesSlot(
    string City, string Place, string Price, string Size, string? Rate, IReadOnlyList<FieldValues>? Where,
    IReadOnlyDictionary<string, FieldValues> Types, FieldWords Bedrooms, FieldWords? States);

internal sealed record Register(string Workflow, string Kind, HomesSlot Slot);

/// <summary>The middle half of the prices. Level says which homes they are of.</summary>
internal sealed record SimilarHomes(
    string Level, long Homes, double? P25, double? Median, double? P75, double? RateP25, double? MedianRate, double? RateP75, DateOnly From, DateOnly To);

/// <summary>The middle price per square metre around a day in the past and now.</summary>
internal sealed record RateChange(double Then, double Now, long HomesThen, long HomesNow);

internal sealed record HomeComparison(HomeCity City, HomePlace Place, SimilarHomes? Sale, SimilarHomes? Rent, RateChange? Since);

/// <param name="Place">Null for a name of the register that the place list does not have.</param>
/// <param name="Change">The rate against the 12 months before, as a share; null when either side has too few homes.</param>
internal sealed record AreaPrice(HomePlace? Place, string Name, long Homes, double? Median, double? Rate, double? Change);

internal sealed record AreaPrices(HomeCity City, DateOnly? From, DateOnly? To, IReadOnlyList<AreaPrice> Areas);

/// <summary>Keeps what the map showed. A new read of the register makes a new key, so nothing old is shown.</summary>
internal sealed class AreaPriceMemo
{
    private const int Most = 200;
    private readonly ConcurrentDictionary<string, AreaPrices> _kept = new(StringComparer.Ordinal);

    public AreaPrices? Get(string key) => _kept.GetValueOrDefault(key);

    public void Keep(string key, AreaPrices prices)
    {
        if (_kept.Count >= Most) _kept.Clear();
        _kept[key] = prices;
    }
}

/// <summary>
/// What homes sold and rented for by area, from the cities' registers (docs/features/homes.md). These are paid prices:
/// they are never mixed with the asking prices of <see cref="HomeQueries"/>.
/// </summary>
internal sealed class AreaPriceQueries(FbmcpDbContext db, Datasets datasets, PostgresFc2QueryEngine engine, AreaPriceMemo memo, TimeProvider time)
{
    public const string Sale = "sale", Rent = "rent";
    public static readonly string[] Kinds = [Sale, Rent];
    public static readonly string[] Types = ["apartment", "house"];
    public static readonly string[] States = ["ready", "offplan"];

    /// <summary>With fewer homes a figure would show the price of a single one.</summary>
    public const int Fewest = 4;

    /// <summary>With fewer similar homes the comparison takes a wider group.</summary>
    public const int FewestSimilar = 10;

    /// <summary>How far the size of a similar home may be off.</summary>
    private const double SizeBand = 0.2;

    private const int MaxBedrooms = 7;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The registers there are: the real-estate workflows of role sales or rents with the slot <c>homes</c>.</summary>
    public async Task<List<Register>> RegistersAsync(CancellationToken ct)
    {
        var list = new List<Register>();
        foreach ((string id, JsonObject? dataset) in (await datasets.OfAsync(null, ct)).OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            if (dataset?["dashboard"] is not JsonObject dash || Presets.Of(dataset, id) != Presets.RealEstate) continue;
            string? kind = HomeFacts.Text(dash, "role") switch { "sales" => Sale, "rents" => Rent, _ => null };
            if (kind is not null && dash["slots"]?["homes"] is JsonObject slot && SlotOf(slot) is { } homes) list.Add(new Register(id, kind, homes));
        }
        return list;
    }

    /// <summary>The slot, or null when a part is missing or misspelled: the workflow then counts as having none.</summary>
    internal static HomesSlot? SlotOf(JsonObject slot)
    {
        try
        {
            return slot.Deserialize<HomesSlot>(Json) is { City: not null, Place: not null, Price: not null, Size: not null, Types: not null, Bedrooms: { Field: not null, Values: not null } } s
                ? s : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Every area with its homes of the last 12 months, the one with the most first.</summary>
    public async Task<AreaPrices> AreasAsync(HomeCity city, string kind, string? type, string? state, int? bedrooms, CancellationToken ct)
    {
        if (await RegisterAsync(city.Id, kind, ct) is not { } r || await LastDayAsync(r, ct) is not { } last) return new AreaPrices(city, null, null, []);
        string key = $"{r.Workflow}|{await NewestAsync(r, ct)}|{last:O}|{type}|{state}|{bedrooms}|{JsonSerializer.Serialize(r.Slot, Json)}";
        if (memo.Get(key) is { } kept) return kept;

        List<QueryFilter> homes = Homes(r.Slot, type, state, bedrooms);
        DateOnly to = last.AddDays(1), from = to.AddYears(-1);
        QueryResponse now = await ByPlaceAsync(r, homes, from, to, ct);
        Dictionary<string, QueryResultRow> before = (await ByPlaceAsync(r, homes, from.AddYears(-1), from, ct)).Rows
            .ToDictionary(x => x.Keys[0] ?? "", StringComparer.Ordinal);
        Dictionary<string, HomePlace> places = city.Places.ToDictionary(p => p.Register, StringComparer.Ordinal);

        var areas = new List<AreaPrice>();
        foreach (QueryResultRow row in now.Rows)
        {
            string name = row.Keys[0] ?? "";
            HomePlace? place = places.GetValueOrDefault(name);
            double? rate = row.Count >= Fewest ? Rate(r.Slot, row.Values) : null;
            double? was = before.TryGetValue(name, out QueryResultRow? old) && old.Count >= FewestSimilar ? Rate(r.Slot, old.Values) : null;
            areas.Add(new AreaPrice(place, place?.Name ?? name, row.Count, row.Count >= Fewest ? row.Values.GetValueOrDefault("p50") : null, rate,
                row.Count >= FewestSimilar && rate is { } n && was is > 0 and { } w ? (n / w) - 1 : null));
        }
        var result = new AreaPrices(city, from, last, [.. areas.OrderByDescending(a => a.Homes).ThenBy(a => a.Name, StringComparer.Ordinal)]);
        memo.Keep(key, result);
        return result;
    }

    /// <summary>
    /// What homes like this one sold and rented for in the last 12 months. It takes the closest group that has enough
    /// homes: same area, type, bedrooms and size; then any size; then any bedrooms; then the whole city.
    /// </summary>
    public async Task<HomeComparison> CompareAsync(HomeCity city, HomePlace place, string type, int? bedrooms, double? size, DateOnly? since, CancellationToken ct)
    {
        Register? sales = await RegisterAsync(city.Id, Sale, ct), rents = await RegisterAsync(city.Id, Rent, ct);
        return new HomeComparison(city, place,
            sales is null ? null : await SimilarAsync(sales, place, type, bedrooms, size, ct),
            // The rents register measures a house in another way than the sales one, so its size cannot be compared.
            rents is null ? null : await SimilarAsync(rents, place, type, bedrooms, type == "house" ? null : size, ct),
            sales is null || since is null ? null : await SinceAsync(sales, place, type, since.Value, ct));
    }

    private async Task<SimilarHomes?> SimilarAsync(Register r, HomePlace place, string type, int? bedrooms, double? size, CancellationToken ct)
    {
        if (!r.Slot.Types.ContainsKey(type) || await LastDayAsync(r, ct) is not { } last) return null;
        DateOnly to = last.AddDays(1), from = to.AddYears(-1);
        var here = new QueryFilter(r.Slot.Place, "eq", place.Register);
        List<QueryFilter> any = Homes(r.Slot, type, "ready", null), rooms = Homes(r.Slot, type, "ready", bedrooms);

        var groups = new List<(string Level, List<QueryFilter> Filters)>();
        if (size is { } s) groups.Add(("size", [here, .. rooms, new QueryFilter(r.Slot.Size, "range", Min: s * (1 - SizeBand), Max: s * (1 + SizeBand))]));
        if (bedrooms is not null) groups.Add(("bedrooms", [here, .. rooms]));
        groups.Add(("type", [here, .. any]));
        groups.Add(("city", rooms));

        foreach ((string level, List<QueryFilter> filters) in groups)
        {
            QueryResponse q = await engine.ExecuteUnpagedAsync(new QueryRequest(r.Workflow, Time: Range(from, to), Filters: filters, Metrics: Quartiles(r.Slot)), ct);
            if (q.TotalRows < FewestSimilar) continue;
            double? V(string name) => q.Overall.GetValueOrDefault(name);
            return new SimilarHomes(level, q.TotalRows, V("p25"), V("p50"), V("p75"), V("rate25"), Rate(r.Slot, q.Overall), V("rate75"), from, last);
        }
        return null;
    }

    /// <summary>The year around the day against the last 12 months. Null when the two overlap or either has too few homes.</summary>
    private async Task<RateChange?> SinceAsync(Register r, HomePlace place, string type, DateOnly since, CancellationToken ct)
    {
        if (!r.Slot.Types.ContainsKey(type) || await LastDayAsync(r, ct) is not { } last) return null;
        DateOnly to = last.AddDays(1), from = to.AddYears(-1);
        if (since.AddMonths(6) > from) return null;
        List<QueryFilter> filters = [new QueryFilter(r.Slot.Place, "eq", place.Register), .. Homes(r.Slot, type, "ready", null)];
        async Task<(long Homes, double? Rate)> Read(DateOnly a, DateOnly b)
        {
            QueryResponse q = await engine.ExecuteUnpagedAsync(new QueryRequest(r.Workflow, Time: Range(a, b), Filters: filters, Metrics: RateOf(r.Slot)), ct);
            return (q.TotalRows, Rate(r.Slot, q.Overall));
        }
        (long n0, double? then) = await Read(since.AddMonths(-6), since.AddMonths(6));
        (long n1, double? now) = await Read(from, to);
        return n0 >= FewestSimilar && n1 >= FewestSimilar && then is > 0 and { } t && now is { } n ? new RateChange(t, n, n0, n1) : null;
    }

    /// <summary>The filters that leave only homes for the open market, of the type, state and bedrooms asked for.</summary>
    private static List<QueryFilter> Homes(HomesSlot slot, string? type, string? state, int? bedrooms)
    {
        List<QueryFilter> filters = [.. (slot.Where ?? []).Select(w => In(w.Field, w.Values))];
        FieldValues[] types = type is null ? [.. slot.Types.Values] : [slot.Types[type]];
        foreach (IGrouping<string, FieldValues> g in types.GroupBy(t => t.Field, StringComparer.Ordinal)) filters.Add(In(g.Key, [.. g.SelectMany(t => t.Values)]));
        if (state is not null && slot.States is { } states && states.Values.TryGetValue(state, out string? word)) filters.Add(In(states.Field, [word]));
        if (bedrooms is { } b) filters.Add(In(slot.Bedrooms.Field, [slot.Bedrooms.Values.GetValueOrDefault(Math.Min(b, MaxBedrooms).ToString(System.Globalization.CultureInfo.InvariantCulture), "-")]));
        // A row without a price or a size is a gift, a share or a mistake.
        filters.Add(new QueryFilter(slot.Price, "range", Min: 1));
        filters.Add(new QueryFilter(slot.Size, "range", Min: 1));
        return filters;
    }

    private static QueryFilter In(string field, IReadOnlyList<string> values) =>
        values.Count == 1 ? new QueryFilter(field, "eq", values[0]) : new QueryFilter(field, "in", Values: values);

    /// <summary>What <see cref="Rate"/> needs.</summary>
    private static QueryMetric[] RateOf(HomesSlot slot) =>
        [new(slot.Price, "p50", "p50"), slot.Rate is null ? new(slot.Size, "p50", "size") : new(slot.Rate, "p50", "rate")];

    private static double? Rate(HomesSlot slot, IReadOnlyDictionary<string, double?> v) =>
        slot.Rate is not null ? v.GetValueOrDefault("rate")
        : v.GetValueOrDefault("p50") is { } price && v.GetValueOrDefault("size") is > 0 and { } size ? price / size : null;

    private static List<QueryMetric> Quartiles(HomesSlot slot)
    {
        List<QueryMetric> metrics = [new(slot.Price, "p25", "p25"), new(slot.Price, "p75", "p75"), .. RateOf(slot)];
        if (slot.Rate is { } rate) metrics.AddRange([new(rate, "p25", "rate25"), new(rate, "p75", "rate75")]);
        return metrics;
    }

    private Task<QueryResponse> ByPlaceAsync(Register r, List<QueryFilter> homes, DateOnly from, DateOnly to, CancellationToken ct) =>
        engine.ExecuteUnpagedAsync(new QueryRequest(r.Workflow, Time: Range(from, to), Filters: homes, GroupBy: [new QueryGroupBy(r.Slot.Place)],
            Metrics: RateOf(r.Slot)), ct);

    private static QueryTime Range(DateOnly from, DateOnly to) =>
        new(new DateTimeOffset(from, TimeOnly.MinValue, TimeSpan.Zero), new DateTimeOffset(to, TimeOnly.MinValue, TimeSpan.Zero));

    private async Task<Register?> RegisterAsync(string city, string kind, CancellationToken ct) =>
        (await RegistersAsync(ct)).Find(r => r.Kind == kind && r.Slot.City == city);

    /// <summary>The last day with rows, but not after today: rent contracts may start later.</summary>
    private async Task<DateOnly?> LastDayAsync(Register r, CancellationToken ct)
    {
        DateOnly today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
        return await db.Database.SqlQuery<DateOnly?>(
            $"""SELECT max(event_day) AS "Value" FROM row_segments WHERE workflow = {r.Workflow} AND rule = '' AND event_day <= {today}""").SingleAsync(ct);
    }

    private Task<long> NewestAsync(Register r, CancellationToken ct) =>
        db.Database.SqlQuery<long>($"""SELECT coalesce(max(seg_id), 0) AS "Value" FROM row_segments WHERE workflow = {r.Workflow}""").SingleAsync(ct);
}
