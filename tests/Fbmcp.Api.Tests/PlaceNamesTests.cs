// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Api.Core.Homes;

namespace Fbmcp.Api.Tests;

public class PlaceNamesTests
{
    private static HomeCity City(string id) => HomePlaces.Cities.Single(c => c.Id == id);

    [Theory]
    [InlineData("Παγκράτι", "Pangrati", "Pagkrati", "PAGRATI")]
    [InlineData("Ευκαρπία", "Efkarpia", "Evkarpia")]
    [InlineData("Πεύκη", "Pefki", "Peyki")]
    [InlineData("Αγία Παρασκευή", "Agia Paraskevi", "Aghia Paraskeyi")]
    [InlineData("Χαλάνδρι", "Chalandri", "Halandri")]
    [InlineData("Αμπελόκηποι", "Ampelokipoi", "Ambelokipi")]
    [InlineData("Εξάρχεια", "Exarchia", "Exarcheia")]
    [InlineData("Άνω Λιόσια", "Ano Liosia", "Ano-Liossia")]
    public void One_place_has_one_form_whatever_its_spelling(params string[] names) =>
        Assert.Single(names.Select(n => PlaceNames.Fold(n, PlaceNames.Greek)).Distinct());

    [Theory]
    [InlineData("Ano Toumpa", "Kato Toumpa")]
    [InlineData("Penteli", "Nea Penteli")]
    [InlineData("Psychiko", "Neo Psychiko")]
    [InlineData("Pefka", "Pefki")]
    public void Names_that_are_only_alike_stay_two(string a, string b) =>
        Assert.NotEqual(PlaceNames.Fold(a, PlaceNames.Greek), PlaceNames.Fold(b, PlaceNames.Greek));

    [Fact]
    public void A_place_nobody_named_by_hand_is_found_by_its_name()
    {
        HomePlace found = HomePlaces.Named(City("athens"), "KAMATERO")!;
        Assert.Equal("athens/kamatero", found.Id);
        Assert.NotNull(found.Lat);
        Assert.Contains("Καματερό", found.Also!);
    }

    [Fact]
    public void A_name_of_several_places_needs_the_part_of_the_city()
    {
        HomeCity athens = City("athens");
        Assert.Null(HomePlaces.Named(athens, "Terpsithea"));
        Assert.Equal("Terpsithea (Piraeus)", HomePlaces.Named(athens, "Terpsithea", "Piraeus")!.Name);
        // The bare name is the town's.
        Assert.Equal("athens/agios-dimitrios", HomePlaces.Named(athens, "Agios Dimitrios")!.Id);
        // Agencies are loose with regions: a name that only one place has is enough.
        Assert.Equal("Glyfada", HomePlaces.Named(athens, "Glyfada", "Athens North")!.Name);
        Assert.Null(HomePlaces.Named(athens, "Athens"));
        Assert.True(HomePlaces.IsWide(athens, "Αθήνα"));
    }

    [Theory]
    [InlineData("Ελευσίνα", "Elefsina")]
    [InlineData("Εύοσμος", "Evosmos")]
    [InlineData("Λουτρά", "Loutra")]
    [InlineData("Kifisia", "Kifisia")]
    public void Greek_names_are_written_the_common_way(string greek, string latin) => Assert.Equal(latin, PlaceNames.Latin(greek));
}
