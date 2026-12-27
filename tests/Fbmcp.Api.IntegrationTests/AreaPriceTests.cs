// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Fbmcp.Api.Core;
using Fbmcp.Api.Core.Homes;

namespace Fbmcp.Api.IntegrationTests;

/// <summary>What homes sold and rented for by area, from a register.</summary>
public class AreaPriceTests(ApiFactory api) : IClassFixture<ApiFactory>
{
    private const string Marina = "Marsa Dubai", Circle = "Al Barsha South Fourth";
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.UtcNow);

    private sealed record Deal(string Area, double Price, double Size = 100, string Rooms = "2 B/R", string Type = "Flat", string Usage = "Residential",
        string State = "Existing Properties", int DaysAgo = 5);

    private async Task Register(string id, string role, bool withRate, IEnumerable<Deal> deals)
    {
        JsonObject slot = JsonNode.Parse("""
            {"city":"dubai","place":"area_name","price":"price","size":"size","where":[{"field":"usage","values":["Residential"]}],
             "types":{"apartment":{"field":"type","values":["Flat"]},"house":{"field":"type","values":["Villa","Town"]}},
             "bedrooms":{"field":"rooms","values":{"0":"Studio","1":"1 B/R","2":"2 B/R"}},
             "states":{"field":"state","values":{"ready":"Existing Properties","offplan":"Off-Plan Properties"}}}
            """)!.AsObject();
        if (withRate) slot["rate"] = "rate";
        JsonObject config = Helpers.Workflow(id);
        config["report"]!["attributes"] = new JsonArray("area_name", "price", "size", "rate", "rooms", "type", "usage", "state");
        config["dataset"] = new JsonObject
        {
            ["shape"] = "events",
            ["fields"] = new JsonObject
            {
                ["area_name"] = "dimension",
                ["price"] = "measure",
                ["size"] = "measure",
                ["rate"] = "measure",
                ["rooms"] = "dimension",
                ["type"] = "dimension",
                ["usage"] = "dimension",
                ["state"] = "dimension",
            },
            ["dashboard"] = new JsonObject { ["preset"] = "real-estate", ["role"] = role, ["currency"] = "AED", ["slots"] = new JsonObject { ["homes"] = slot } },
        };
        using HttpClient portal = api.PortalClient("operator");
        using var req = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/workflows/{id}/config") { Content = JsonContent.Create(new { config }) };
        req.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
        using HttpResponseMessage saved = await portal.SendAsync(req);
        Assert.True(saved.StatusCode == HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());

        using HttpClient agent = await api.IngestClient("agent-" + id, id);
        string run = Ids.NewUlid(DateTimeOffset.UtcNow);
        int line = 0;
        JsonObject[] rows = [.. deals.Select(d =>
        {
            var at = new DateTimeOffset(Today.AddDays(-d.DaysAgo), new TimeOnly(6, 0), TimeSpan.Zero);
            string N(double v) => v.ToString(CultureInfo.InvariantCulture);
            JsonObject row = Rows.Detail("agent-" + id, run, $"{id},{++line}", line: line, ts: at.ToUnixTimeMilliseconds() * 1_000_000, attrs: new JsonObject
            {
                ["area_name"] = d.Area, ["price"] = N(d.Price), ["size"] = N(d.Size), ["rate"] = N(d.Price / d.Size), ["rooms"] = d.Rooms,
                ["type"] = d.Type, ["usage"] = d.Usage, ["state"] = d.State,
            });
            row["event_date"] = at.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            row["workflow"] = id;
            return row;
        })];
        // One batch holds one day.
        int request = 0;
        foreach (IGrouping<string, JsonObject> day in rows.GroupBy(r => r["event_date"].S()))
        {
            using HttpResponseMessage r = await agent.PostAsJsonAsync("/ingest/rows", Rows.Batch(++request, [.. day]));
            Assert.True(r.StatusCode == HttpStatusCode.NoContent, await r.Content.ReadAsStringAsync());
        }
    }

    private static IEnumerable<Deal> Times(int n, Deal d) => Enumerable.Repeat(d, n);

    private static double D(JsonNode? n) => n!.GetValue<double>();

    [Fact]
    public async Task Areas_and_similar_homes_come_from_homes_for_the_open_market_only()
    {
        await Register("dxb-sales", "sales", withRate: true,
        [
            .. Times(6, new Deal(Marina, 1_800_000)), .. Times(6, new Deal(Marina, 2_200_000)),
            .. Times(12, new Deal(Marina, 6_000_000, 300)),
            .. Times(12, new Deal(Marina, 1_000_000, DaysAgo: 600)),
            .. Times(3, new Deal(Marina, 900_000, Rooms: "1 B/R")),
            .. Times(5, new Deal(Marina, 99_000_000, Usage: "Commercial")), .. Times(5, new Deal(Marina, 99_000_000, State: "Off-Plan Properties")),
            .. Times(3, new Deal(Circle, 500_000)), .. Times(4, new Deal("Not in the list", 700_000, Type: "Villa")),
        ]);
        await Register("dxb-rents", "rents", withRate: false, [.. Times(11, new Deal(Circle, 80_000)), new Deal(Circle, 80_000, 373_000_000), new Deal(Circle, 80_000, DaysAgo: -30),
            .. Times(11, new Deal(Marina, 200_000, Type: "Villa"))]);
        using HttpClient c = api.PortalClient("viewer");

        JsonObject city = (await c.GetFromJsonAsync<JsonArray>("/api/v1/homes/places"))!.Single(x => x!["id"].S() == "dubai")!.AsObject();
        Assert.Equal(["sale", "rent"], city["kinds"]!.AsArray().Select(k => k.S()));
        Assert.Contains("OpenStreetMap", city["credit"].S(), StringComparison.Ordinal);

        JsonObject ready = (await c.GetFromJsonAsync<JsonObject>("/api/v1/homes/areas?city=dubai&state=ready"))!;
        JsonObject[] areas = [.. ready["areas"]!.AsArray().Select(a => a!.AsObject())];
        JsonObject marina = areas[0];
        Assert.Equal(("dubai/marsa-dubai", "Dubai Marina", 27L), (marina["placeId"].S(), marina["name"].S(), marina["homes"]!.GetValue<long>()));
        Assert.InRange(D(marina["change"]), 0.75, 1.25); // About 20,000 per m² against 10,000 the year before.
        // Three sales are too few to show a price. An area that is not in the list still counts.
        JsonObject circle = areas.Single(a => a["name"].S() == "Jumeirah Village Circle");
        Assert.Null(circle["median"]);
        JsonObject other = areas.Single(a => a["name"].S() == "Not in the list");
        Assert.Null(other["placeId"]);
        Assert.InRange(D(other["median"]), 690_000, 710_000);

        // One absurd size does not spoil the rent per m²; a contract that starts later does not count yet.
        JsonObject rents = (await c.GetFromJsonAsync<JsonObject>("/api/v1/homes/areas?city=dubai&kind=rent"))!;
        Assert.Equal(12, rents["areas"]![0]!["homes"]!.GetValue<long>());
        Assert.InRange(D(rents["areas"]![0]!["rate"]), 780, 820);

        async Task<JsonObject> Compare(object home)
        {
            using HttpResponseMessage r = await c.PostAsJsonAsync("/api/v1/homes/compare", home);
            Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
            return (await r.Content.ReadFromJsonAsync<JsonObject>())!;
        }
        JsonObject same = await Compare(new { placeId = "dubai/marsa-dubai", type = "apartment", bedrooms = 2, size = 95, since = Today.AddDays(-600) });
        Assert.Equal(("size", 12L), (same["sale"]!["level"].S(), same["sale"]!["homes"]!.GetValue<long>()));
        Assert.InRange(D(same["sale"]!["p25"]), 1_780_000, 1_820_000);
        Assert.InRange(D(same["sale"]!["p75"]), 2_170_000, 2_230_000);
        Assert.Equal(12, same["since"]!["homesThen"]!.GetValue<long>());
        Assert.InRange(D(same["since"]!["then"]), 9_900, 10_100);
        // The Marina has no rents, so the city's stand in.
        Assert.Equal("city", same["rent"]!["level"].S());

        Assert.Equal("bedrooms", (await Compare(new { placeId = "dubai/marsa-dubai", type = "apartment", bedrooms = 2, size = 900 }))["sale"]!["level"].S());
        Assert.Equal("type", (await Compare(new { placeId = "dubai/marsa-dubai", type = "apartment", bedrooms = 1, size = 100 }))["sale"]!["level"].S());
        // The two registers measure a house differently, so its rent is not compared by size.
        Assert.Equal("bedrooms", (await Compare(new { placeId = "dubai/marsa-dubai", type = "house", bedrooms = 2, size = 100 }))["rent"]!["level"].S());
        JsonObject none = await Compare(new { placeId = "dubai/marsa-dubai", type = "house", since = Today.AddDays(-20) });
        Assert.Null(none["sale"]);
        Assert.Null(none["since"]);
    }

    [Fact]
    public async Task Unknown_values_are_refused_and_anyone_signed_in_may_read()
    {
        using HttpClient c = api.PortalClient("viewer"), anonymous = api.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/v1/homes/places")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.GetAsync("/api/v1/homes/areas?city=atlantis")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.GetAsync("/api/v1/homes/areas?city=dubai&type=castle")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync("/api/v1/homes/compare", new { placeId = "x", type = "house" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync("/api/v1/homes/compare", new { placeId = "dubai/marsa-dubai", type = "house", size = 0 })).StatusCode);
    }

    [Fact]
    public void Every_place_has_one_id_and_one_register_name()
    {
        foreach (HomeCity city in HomePlaces.Cities)
        {
            Assert.Equal(city.Places.Count, city.Places.Select(p => p.Id).Distinct().Count());
            Assert.Equal(city.Places.Count, city.Places.Select(p => p.Register).Distinct().Count());
            Assert.All(city.Places, p => Assert.StartsWith(city.Id + "/", p.Id, StringComparison.Ordinal));
            Assert.All(city.Places, p => Assert.Equal(p.Lat is null, p.Lon is null));
            Assert.Equal(city.Places.Count, city.Places.Select(p => p.Name).Distinct().Count());
            // A place's own name never means another one.
            if (city.Adverts is not null) Assert.All(city.Places, p => Assert.Same(p, HomePlaces.Named(city, p.Name)));
        }
    }
}
