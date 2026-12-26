// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using Fbmcp.Api.Core.Homes;

namespace Fbmcp.Api.Tests;

/// <summary>What an advert says, and which adverts become one home (docs/features/homes.md).</summary>
public class HomeTests
{
    private static JsonObject Facts(string name, string value) => new() { [name] = value };

    [Theory]
    [InlineData("Ground floor", 0.0)]
    [InlineData("Raised ground floor", 0.3)]
    [InlineData("1st raised", 1.2)]
    [InlineData("2 nd", 2.0)]
    [InlineData("Floor 16", 16.0)]
    [InlineData("Mezzanine", 0.5)]
    [InlineData("Semi Basement", -0.5)]
    [InlineData("Basement", -1.0)]
    [InlineData("", null)]
    public void Floors(string text, double? floor) => Assert.Equal(floor, HomeFacts.Floor(Facts("floor", text)));

    [Theory]
    [InlineData("Thessaloniki - Suburbs", "", "Thessaloniki")]
    [InlineData("Southern Suburbs", "", "Attica")]
    [InlineData("Athens West", "", "Attica")]
    [InlineData("West Greece", "", "Mainland")]
    [InlineData("Halkidiki", "", "Chalkidiki")]
    [InlineData("Central Greece", "", "Mainland,Islands")]
    [InlineData("Saronic Islands", "", "Islands,Attica,Peloponnese")]
    [InlineData("Attica", "Kythira", "Attica,Peloponnese,Islands")]
    [InlineData("Crete", "", "Islands")]
    [InlineData("", "", "")]
    public void Regions(string region, string area, string expected) =>
        Assert.Equal(expected, string.Join(",", HomeFacts.Regions(new JsonObject { ["region"] = region, ["area"] = area })));

    [Fact]
    public void Prices_types_and_energy()
    {
        Assert.Null(HomeFacts.Price(Facts("price_eur", "1")));
        Assert.Equal(154000, HomeFacts.Price(Facts("price_aed", "154000")));
        Assert.Equal("house", HomeFacts.Type(Facts("property_type", "Detached house")));
        Assert.Equal("apartment", HomeFacts.Type(Facts("property_type", "Apartment")));
        Assert.Null(HomeFacts.Type(Facts("property_type", "Residential")));
        Assert.Equal(6, HomeFacts.Energy(Facts("energy_class", "B+")));
        Assert.Null(HomeFacts.Energy(Facts("energy_class", "Pending")));
    }

    [Theory]
    [InlineData("Apartment", null, true)]
    [InlineData("Villa", null, true)]
    [InlineData("Residential", null, true)]
    [InlineData("", "2", true)]
    [InlineData("", null, false)]
    [InlineData("Building plot", null, false)]
    [InlineData("Residential complex", "9", false)]
    [InlineData("Commercial", "1", false)]
    [InlineData("Office space", null, false)]
    public void Only_places_to_live_in_are_homes(string type, string? bedrooms, bool home) =>
        Assert.Equal(home, HomeFacts.IsDwelling(new JsonObject { ["property_type"] = type, ["bedrooms"] = bedrooms }));

    [Fact]
    public void A_new_flat_or_one_without_a_year_is_not_comparable()
    {
        static JsonObject Flat(string? year) => new() { ["price_eur"] = "100000", ["size_sqm"] = "50", ["year_built"] = year };
        Assert.True(HomeMatch.IsComparable(Flat("1970")));
        Assert.False(HomeMatch.IsComparable(Flat("2015")));
        Assert.False(HomeMatch.IsComparable(Flat(null)));
    }

    private static readonly DateOnly Day = new(2026, 12, 25);

    private static Dictionary<long, HomeAdvert> Adverts(params (long N, string Source)[] adverts) =>
        adverts.ToDictionary(a => a.N, a => new HomeAdvert(a.N, a.Source, Day, Day));

    private static HomeLink Rule(long a, long b, double bits = 10) => new(a, b, true, bits, null);
    private static HomeLink Possible(long a, long b) => new(a, b, false, 5, null);
    private static HomeLink Answer(long a, long b, string answer, bool rule = false) => new(a, b, rule, 10, answer);

    private static string Homes(Dictionary<long, HomeAdvert> adverts, params HomeLink[] links) =>
        string.Join(" ", HomeGroups.Of(adverts, links).Homes.GroupBy(h => h.Value).OrderBy(g => g.Key).Select(g => string.Join("+", g.Select(x => x.Key).Order())));

    [Fact]
    public void A_person_wins_over_the_matching()
    {
        Dictionary<long, HomeAdvert> two = Adverts((1, "a"), (2, "b"));
        Assert.Equal("1+2", Homes(two, Rule(1, 2)));
        Assert.Equal("1 2", Homes(two, Possible(1, 2)));
        Assert.Equal("1+2", Homes(two, Answer(1, 2, "same")));
        Assert.Equal("1 2", Homes(two, Answer(1, 2, "different", rule: true)));
        Assert.Equal("1 2", Homes(two, Answer(1, 2, "unsure", rule: true)));
    }

    [Fact]
    public void A_listing_joins_a_home_only_when_it_fits_all_of_it()
    {
        Dictionary<long, HomeAdvert> three = Adverts((1, "a"), (2, "b"), (3, "c"));
        Assert.Equal("1+2 3", Homes(three, Rule(1, 2, 20), Rule(2, 3)));
        Assert.Equal("1+2+3", Homes(three, Rule(1, 2, 20), Rule(2, 3), Possible(1, 3)));
        Assert.Equal("1+2 3", Homes(three, Rule(1, 2, 20), Rule(2, 3), Answer(1, 3, "different")));
        // The answers do not agree with each other: the last link is refused and shown.
        (_, List<(long A, long B)> refused) = HomeGroups.Of(three, [Answer(1, 2, "same"), Answer(2, 3, "same"), Answer(1, 3, "different")]);
        Assert.Equal([(2, 3)], refused);
    }

    [Fact]
    public void Two_adverts_online_at_one_agency_are_two_homes_unless_a_person_says_otherwise()
    {
        Dictionary<long, HomeAdvert> three = Adverts((1, "a"), (2, "b"), (3, "a"));
        Assert.Equal("1+2 3", Homes(three, Rule(1, 2, 20), Rule(2, 3), Possible(1, 3)));
        // The answer comes first, whatever the score of the other link.
        Assert.Equal("1 2+3", Homes(three, Rule(1, 2, 20), Answer(2, 3, "same"), Possible(1, 3)));
        Assert.Equal("1+2+3", Homes(three, Answer(1, 2, "same"), Answer(2, 3, "same"), Answer(1, 3, "same")));
        // The first advert was gone before the second one came: the home was listed again.
        three[1] = three[1] with { First = Day.AddDays(-9), Last = Day.AddDays(-5) };
        Assert.Equal("1+2+3", Homes(three, Rule(1, 2, 20), Rule(2, 3), Possible(1, 3)));
    }

    [Fact]
    public void Taking_a_link_away_gives_the_old_homes_back()
    {
        Dictionary<long, HomeAdvert> four = Adverts((1, "a"), (2, "b"), (3, "a"), (4, "b"));
        HomeLink[] links = [Rule(1, 2), Rule(3, 4)];
        Assert.Equal("1+2 3+4", Homes(four, links));
        Assert.Equal("1+2 3 4", Homes(four, links[0], Answer(3, 4, "different", rule: true)));
        Assert.Equal("1+2 3+4", Homes(four, links));
    }

    [Fact]
    public void The_middle_of_two_prices_is_their_mean()
    {
        Assert.Equal(150, HomeQueries.Quantile([200, 100], 0.5));
        Assert.Equal(200, HomeQueries.Quantile([900, 100, 200], 0.5));
        Assert.Null(HomeQueries.Quantile([], 0.5));
    }
}
