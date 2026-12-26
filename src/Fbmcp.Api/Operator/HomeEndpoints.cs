// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using System.Text.Json.Nodes;
using Fbmcp.Api.Auth;
using Fbmcp.Api.Core.Homes;
using Fbmcp.Api.Core.Portal;
using Fbmcp.Api.Data;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace Fbmcp.Api.Operator;

/// <summary>
/// Homes that several agencies advertise (docs/features/homes.md). Everyone reads the totals; single adverts are for
/// operators, who check them.
/// </summary>
internal static class HomeEndpoints
{
    private const int MaxPageSize = 50;

    public static void Map(RouteGroupBuilder api)
    {
        RouteGroupBuilder g = api.MapGroup("/homes").WithTags("Homes");
        g.MapGet("", Status).WithName("getHomes").RequireAuthorization(Policies.Viewer);
        g.MapGet("/totals", Totals).WithName("getHomeTotals").RequireAuthorization(Policies.Viewer);
        g.MapGet("/places", Places).WithName("listHomePlaces").RequireAuthorization(Policies.Viewer);
        g.MapGet("/areas", Areas).WithName("getHomeAreas").RequireAuthorization(Policies.Viewer);
        g.MapPost("/compare", Compare).WithName("compareHome").RequireAuthorization(Policies.Viewer);
        g.MapGet("/pairs", Pairs).WithName("listHomePairs").RequireAuthorization(Policies.Operator);
        g.MapPut("/pairs/answer", Answer).WithName("answerHomePair").RequireAuthorization(Policies.Operator);
    }

    private static async Task<Ok<IReadOnlyList<HomeMarketDto>>> Status(HomeQueries homes, CancellationToken ct) =>
        TypedResults.Ok<IReadOnlyList<HomeMarketDto>>([.. (await homes.StatusAsync(ct)).Select(m => new HomeMarketDto(
            m.Market, m.Listings, m.Homes, m.SharedHomes, m.OtherListings, [.. m.Agencies.Select(a => new HomeAgencyDto(a.Workflow, a.Name, a.Listings, a.Day))],
            new HomePairCountsDto(m.Pairs.Joined, m.Pairs.JoinedOpen, m.Pairs.JoinedSame, m.Pairs.JoinedDifferent, m.Pairs.JoinedUnsure,
                m.Pairs.PossibleOpen, m.Pairs.Answered, m.Pairs.Refused),
            m.Waiting, m.MatchedAt, m.Note))]);

    /// <summary>The homes online now, each counted once, by region, area, property_type or bedrooms.</summary>
    private static async Task<Results<Ok<HomeTotalsDto>, ValidationProblem>> Totals(
        [FromQuery] string market, HomeQueries homes, CancellationToken ct,
        [FromQuery] string purpose = "sale", [FromQuery] string groupBy = "region", [FromQuery] string? region = null)
    {
        var errors = new Dictionary<string, string[]>();
        OneOf(errors, "purpose", purpose, HomeQueries.Purposes);
        OneOf(errors, "groupBy", groupBy, HomeQueries.Groupings);
        if (errors.Count > 0) return TypedResults.ValidationProblem(errors);
        HomeTotals t = await homes.TotalsAsync(market, purpose, groupBy, region, ct);
        return TypedResults.Ok(new HomeTotalsDto([.. t.Items.Select(Dto)], Dto(t.All)));
    }

    /// <summary>The cities with their areas, for the map and for saying where a home is.</summary>
    private static async Task<Ok<IReadOnlyList<HomeCityDto>>> Places(AreaPriceQueries prices, AskingPriceQueries asking, CancellationToken ct)
    {
        ILookup<string, string> kinds = (await prices.RegistersAsync(ct)).ToLookup(r => r.Slot.City, r => r.Kind, StringComparer.Ordinal);
        var list = new List<HomeCityDto>();
        // The cities with paid prices first.
        foreach (HomeCity c in HomePlaces.Cities.OrderBy(c => c.Adverts is not null))
        {
            // Too few rents are offered for a map of them.
            string[] has = c.Adverts is null ? [.. AreaPriceQueries.Kinds.Where(k => kinds[c.Id].Contains(k))] : await asking.AnyAsync(c, ct) ? [AreaPriceQueries.Sale] : [];
            list.Add(new HomeCityDto(c.Id, c.Name, c.Currency, c.Credit, c.Adverts is not null, has, c.Outline,
                [.. c.Places.Select(p => new HomePlaceDto(p.Id, p.Name, p.Also ?? [], p.Lat, p.Lon))]));
        }
        return TypedResults.Ok<IReadOnlyList<HomeCityDto>>(list);
    }

    /// <summary>What homes sold or rented for in each area of a city in the last 12 months; in a city without a register, what they are offered for now.</summary>
    private static async Task<Results<Ok<HomeAreasDto>, ValidationProblem>> Areas(
        [FromQuery] string city, AreaPriceQueries prices, AskingPriceQueries asking, CancellationToken ct,
        [FromQuery] string kind = AreaPriceQueries.Sale, [FromQuery] string? type = null, [FromQuery] string? state = null, [FromQuery] int? bedrooms = null)
    {
        var errors = new Dictionary<string, string[]>();
        HomeCity? found = HomePlaces.Cities.FirstOrDefault(c => c.Id == city);
        if (found is null) errors["city"] = ["not a known city"];
        OneOf(errors, "kind", kind, AreaPriceQueries.Kinds);
        if (type is not null) OneOf(errors, "type", type, AreaPriceQueries.Types);
        if (state is not null) OneOf(errors, "state", state, AreaPriceQueries.States);
        if (bedrooms is < 0 or > 100) errors["bedrooms"] = ["from 0 to 100"];
        if (errors.Count > 0) return TypedResults.ValidationProblem(errors);
        AreaPrices a = found!.Adverts is null ? await prices.AreasAsync(found, kind, type, state, bedrooms, ct) : await asking.AreasAsync(found, kind, type, bedrooms, ct);
        return TypedResults.Ok(new HomeAreasDto(a.City.Id, a.City.Currency, a.From, a.To,
            [.. a.Areas.Select(x => new HomeAreaDto(x.Place?.Id, x.Name, x.Homes, x.Median, x.Rate, x.Change))]));
    }

    /// <summary>What homes like this one sold and rented for, or are offered for in a city without a register. The home itself is not stored.</summary>
    private static async Task<Results<Ok<HomeComparisonDto>, ValidationProblem>> Compare(
        [FromBody] CompareHomeRequest body, AreaPriceQueries prices, AskingPriceQueries asking, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        (HomeCity City, HomePlace Place)? at = HomePlaces.Find(body.PlaceId);
        if (at is null) errors["placeId"] = ["not a known place"];
        OneOf(errors, "type", body.Type, AreaPriceQueries.Types);
        if (body.Bedrooms is < 0 or > 100) errors["bedrooms"] = ["from 0 to 100"];
        if (body.Size is <= 0 or > 100_000) errors["size"] = ["more than 0, at most 100000"];
        if (body.Since is { Year: < 1900 or > 2200 }) errors["since"] = ["from 1900 to 2200"];
        if (errors.Count > 0) return TypedResults.ValidationProblem(errors);
        (HomeCity city, HomePlace place) = at!.Value;
        HomeComparison c = city.Adverts is null
            ? await prices.CompareAsync(city, place, body.Type, body.Bedrooms, body.Size, body.Since, ct)
            : await asking.CompareAsync(city, place, body.Type, body.Bedrooms, body.Size, ct);
        return TypedResults.Ok(new HomeComparisonDto(c.Place.Id, c.Place.Name, c.City.Name, c.City.Currency, c.City.Credit, c.City.Adverts is not null, Dto(c.Sale), Dto(c.Rent),
            c.Since is { } s ? new HomeRateChangeDto(s.Then, s.Now, s.HomesThen, s.HomesNow) : null));
    }

    /// <summary>Pairs of adverts: joined (by the matching, not checked), possible (not checked), answered or refused.</summary>
    private static async Task<Results<Ok<HomePairPageDto>, ValidationProblem>> Pairs(
        [FromQuery] string market, HomeQueries homes, CancellationToken ct,
        [FromQuery] string state = "joined", [FromQuery] int page = 1, [FromQuery] int pageSize = 10)
    {
        var errors = new Dictionary<string, string[]>();
        OneOf(errors, "state", state, HomeQueries.States);
        if (page < 1) errors["page"] = ["1 or more"];
        if (pageSize is < 1 or > MaxPageSize) errors["pageSize"] = [$"from 1 to {MaxPageSize}"];
        if (errors.Count > 0) return TypedResults.ValidationProblem(errors);
        (List<PairView> items, int total) = await homes.PairsAsync(market, state, page, pageSize, ct);
        return TypedResults.Ok(new HomePairPageDto([.. items.Select(Dto)], total));
    }

    /// <summary>Stores or takes back (null) the answer about two adverts and puts the homes together again.</summary>
    private static async Task<Results<Ok<HomePairDto>, ValidationProblem, NotFound>> Answer(
        [FromBody] AnswerHomePairRequest body, ClaimsPrincipal principal, HomeService service, HomeQueries homes, PortalActionLog log, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        if (body.Answer is not null) OneOf(errors, "answer", body.Answer, [HomeGroups.Same, HomeGroups.Different, HomeGroups.Unsure]);
        if (errors.Count > 0) return TypedResults.ValidationProblem(errors);
        PortalUser user = PortalUserClaims.Of(principal);
        HomePair? pair = await service.AnswerAsync((body.A.Workflow, body.A.ListingId), (body.B.Workflow, body.B.ListingId), body.Answer, user.Name, ct);
        if (pair is null) return TypedResults.NotFound();
        await log.RecordAsync(user, "home-pair.answered", "home-pair", $"{pair.A}-{pair.B}", new JsonObject { ["answer"] = body.Answer }, ct);
        return TypedResults.Ok(Dto(await homes.ViewAsync(pair, ct)));
    }

    private static void OneOf(Dictionary<string, string[]> errors, string name, string value, string[] allowed)
    {
        if (!allowed.Contains(value, StringComparer.Ordinal)) errors[name] = [$"one of {string.Join(", ", allowed)}"];
    }

    private static HomeTotalDto Dto(HomeTotal t) => new(t.Value, t.Homes, t.Listings, t.Priced, t.P25, t.Median, t.P75, t.MedianRate);

    private static SimilarHomesDto? Dto(SimilarHomes? s) =>
        s is null ? null : new(s.Level, s.Homes, s.P25, s.Median, s.P75, s.RateP25, s.MedianRate, s.RateP75, s.From, s.To);

    private static HomeAdvertDto Dto(PairSide s) => new(s.Workflow, s.Agency, s.ListingId, s.FirstDay, s.LastDay, s.Online, s.Home, s.Facts);

    private static HomePairDto Dto(PairView v) => new(Dto(v.A), Dto(v.B), v.Pair.JoinedAt, v.Pair.SeenAt is null ? null : v.Pair.Probability,
        v.Pair.Caution, v.Pair.Answer, v.Pair.AnsweredBy, v.Pair.AnsweredAt, v.Pair.Refused);
}
