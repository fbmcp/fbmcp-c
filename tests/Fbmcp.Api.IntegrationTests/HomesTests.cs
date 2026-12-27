// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Fbmcp.Api.Core;
using Fbmcp.Api.Core.Dedupe;
using Fbmcp.Api.Core.Homes;
using Fbmcp.Api.Core.Ml;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Fbmcp.Api.IntegrationTests;

/// <summary>Stands in for fbmcp-ml: pairs of the same size are the same home, or possible when the prices differ.</summary>
public sealed class FakeMatching : HttpMessageHandler
{
    public bool Down { get; set; }
    public List<JsonObject> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (Down) throw new HttpRequestException("down");
        JsonObject body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!.AsObject();
        Requests.Add(body);
        JsonObject[] records = [.. body["records"]!.AsArray().Select(r => r!.AsObject())];
        var pairs = new JsonArray();
        for (int i = 0; i < records.Length; i++)
        {
            for (int j = i + 1; j < records.Length; j++)
            {
                JsonNode x = records[i]["values"]!, y = records[j]["values"]!;
                if (x["size"]!.ToString() != y["size"]!.ToString()) continue;
                bool same = x["price"]!.ToString() == y["price"]!.ToString();
                pairs.Add(new JsonObject
                {
                    ["a"] = records[i]["id"].S(),
                    ["b"] = records[j]["id"].S(),
                    ["decision"] = same ? "same" : "possible",
                    ["probability"] = same ? 0.99 : 0.9,
                    ["bits"] = same ? 12.0 : 6.0,
                    ["caution"] = same ? null : "differs",
                    ["reasons"] = new JsonArray(),
                });
            }
        }
        var answer = new JsonObject { ["pairs"] = pairs, ["model"] = new JsonObject { ["learned"] = true } };
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer.ToJsonString(), Encoding.UTF8, "application/json") };
    }
}

public sealed class HomesApi : ApiFactory
{
    public FakeMatching Matching { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Ml:BaseUrl", "http://fbmcp-ml.test");
        builder.ConfigureServices(s => s.AddHttpClient<MlClient>().ConfigurePrimaryHttpMessageHandler(() => Matching));
    }
}

/// <summary>Agencies, their reads and the matching, for the tests of adverts.</summary>
public abstract class HomesBase(HomesApi api) : IClassFixture<HomesApi>
{
    protected HomesApi Api { get; } = api;

    protected sealed record Ad(string Id, string Size, string? Price, string Purpose = "sale", string Type = "Apartment", string Area = "", string Near = "", string Region = "Attica", string Beds = "2",
        string Period = "");

    protected async Task Agency(string id, string currency)
    {
        JsonObject config = Helpers.Workflow(id);
        config["report"]!["attributes"] = new JsonArray("listing_id", "purpose", "region", "area", "neighbourhood", "bedrooms", "rental_period", "size_sqm", "price_eur", "year_built", "property_type", "agent_name");
        config["dataset"] = new JsonObject
        {
            ["shape"] = "measurements",
            ["dedupe"] = true,
            ["key"] = new JsonArray("listing_id", "@time"),
            ["fields"] = new JsonObject
            {
                ["listing_id"] = "id",
                ["purpose"] = "dimension",
                ["region"] = "dimension",
                ["area"] = "dimension",
                ["neighbourhood"] = "dimension",
                ["bedrooms"] = "dimension",
                ["rental_period"] = "dimension",
                ["size_sqm"] = "measure",
                ["price_eur"] = "measure",
                ["year_built"] = "measure",
                ["property_type"] = "dimension",
                ["agent_name"] = "personal",
            },
            ["subject"] = new JsonObject { ["field"] = "listing_id", ["label"] = "Listing" },
            ["dashboard"] = new JsonObject { ["preset"] = "real-estate", ["role"] = "listings", ["currency"] = currency },
        };
        using HttpClient portal = Api.PortalClient("operator");
        using var req = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/workflows/{id}/config") { Content = JsonContent.Create(new { config }) };
        req.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
        using HttpResponseMessage r = await portal.SendAsync(req);
        Assert.True(r.StatusCode == HttpStatusCode.OK, await r.Content.ReadAsStringAsync());
    }

    protected async Task Read(string workflow, int day, string status, params Ad[] ads)
    {
        using HttpClient a = await Client(workflow);
        await Task.Delay(3);
        string run = Ids.NewUlid(DateTimeOffset.UtcNow);
        var at = new DateTimeOffset(2026, 11, day, 6, 0, 0, TimeSpan.Zero);
        JsonObject[] rows = [.. ads.Select((ad, i) =>
        {
            JsonObject row = Rows.Detail("agent-" + workflow, run, $"{day},{ad.Id},{ad.Price}", terminal: "Agency " + workflow, line: i + 1,
                ts: at.ToUnixTimeMilliseconds() * 1_000_000, attrs: new JsonObject
                {
                    ["listing_id"] = ad.Id, ["purpose"] = ad.Purpose, ["region"] = ad.Region, ["area"] = ad.Area, ["neighbourhood"] = ad.Near,
                    ["bedrooms"] = ad.Beds, ["rental_period"] = ad.Period, ["size_sqm"] = ad.Size, ["price_eur"] = ad.Price,
                    ["year_built"] = "1970", ["property_type"] = ad.Type, ["agent_name"] = "Ann",
                });
            row["event_date"] = at.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            row["workflow"] = workflow;
            return row;
        })];
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/rows", Rows.Batch(1, rows))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/runs", new JsonObject
        {
            ["run_id"] = run,
            ["instance"] = "agent-" + workflow,
            ["workflow"] = workflow,
            ["status"] = status,
            ["started_at"] = DateTimeOffset.UtcNow.AddSeconds(-1),
            ["finished_at"] = DateTimeOffset.UtcNow,
        })).StatusCode);
        await Api.WithScope(sp => sp.GetRequiredService<DedupeService>().ProcessWorkflowAsync(workflow, default));
    }

    private readonly Dictionary<string, string> _tokens = [];

    protected async Task<HttpClient> Client(string workflow)
    {
        if (!_tokens.TryGetValue(workflow, out string? token))
        {
            using HttpClient first = await Api.IngestClient("agent-" + workflow, workflow);
            _tokens[workflow] = token = first.DefaultRequestHeaders.Authorization!.Parameter!;
        }
        HttpClient c = Api.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    protected Task<IReadOnlyList<string>> Match() => Api.WithScope(sp => sp.GetRequiredService<HomeService>().RunAsync(default));

    protected async Task<JsonObject> Market(string market)
    {
        using HttpClient c = Api.PortalClient("viewer");
        return (await c.GetFromJsonAsync<JsonArray>("/api/v1/homes"))!.Single(m => m!["market"].S() == market)!.AsObject();
    }

    protected async Task<JsonObject> All(string market, string more = "")
    {
        using HttpClient c = Api.PortalClient("viewer");
        return (await c.GetFromJsonAsync<JsonObject>($"/api/v1/homes/totals?market={market}{more}"))!["all"]!.AsObject();
    }

    protected static async Task<HttpResponseMessage> Answer(HttpClient c, (string Workflow, string Id) a, (string Workflow, string Id) b, string? answer) =>
        await c.PutAsJsonAsync("/api/v1/homes/pairs/answer",
            new { a = new { workflow = a.Workflow, listingId = a.Id }, b = new { workflow = b.Workflow, listingId = b.Id }, answer });

    protected static int I(JsonNode? n) => n!.GetValue<int>();

}

/// <summary>Adverts of one home at several agencies are counted once.</summary>
public class HomesTests(HomesApi api) : HomesBase(api)
{
    [Fact]
    public async Task A_home_at_two_agencies_counts_once_and_a_person_can_part_it_again()
    {
        await Agency("homes-a", "EUR");
        await Agency("homes-b", "EUR");
        Ad[] a = [new("1", "50", "100000"), new("2", "80", "200000"), new("3", "99", null), new("4", "60", "700", "rent"), new("5", "4000", "90000", Type: "Building plot")];
        await Read("homes-a", 1, "succeeded", a);
        await Read("homes-b", 1, "succeeded", new Ad("x", "50", "100000"), new Ad("y", "80", "240000"));
        Assert.Equal(["EUR"], await Match());

        JsonObject market = await Market("EUR");
        Assert.Equal((6, 5, 1), (I(market["listings"]), I(market["homes"]), I(market["sharedHomes"])));
        Assert.Equal(1, I(market["otherListings"]));
        Assert.Equal((1, 1, 1), (I(market["pairs"]!["joined"]), I(market["pairs"]!["joinedOpen"]), I(market["pairs"]!["possibleOpen"])));
        Assert.Equal("Agency homes-a", market["agencies"]![0]!["name"].S());
        // The home without a price counts, but not in the prices.
        JsonObject sale = await All("EUR");
        Assert.Equal((4, 5, 3), (I(sale["homes"]), I(sale["listings"]), I(sale["priced"])));
        Assert.Equal(200000, sale["median"]!.GetValue<double>());
        Assert.Equal(1, I((await All("EUR", "&purpose=rent"))["homes"]));
        Assert.Equal(0, I((await All("EUR", "&region=Thessaloniki"))["homes"]));

        // Nothing new: nothing is asked again.
        int asked = Api.Matching.Requests.Count;
        Assert.Empty(await Match());
        Assert.Equal(asked, Api.Matching.Requests.Count);
        // Neither the agent's name nor the address of the advert goes to fbmcp-ml.
        Assert.DoesNotContain("Ann", Api.Matching.Requests[^1].ToJsonString(), StringComparison.Ordinal);
        Assert.DoesNotContain(await Api.WithDb(db => db.HomeListings.Select(l => l.Facts).ToListAsync()), f => f.Contains("Ann", StringComparison.Ordinal));

        using HttpClient op = Api.PortalClient("operator");
        using (HttpResponseMessage r = await Answer(op, ("homes-b", "y"), ("homes-a", "2"), "same"))
        {
            JsonObject pair = (await r.Content.ReadFromJsonAsync<JsonObject>())!;
            Assert.Equal(pair["a"]!["home"]!.GetValue<long>(), pair["b"]!["home"]!.GetValue<long>());
            Assert.Equal("alice", pair["answeredBy"].S());
        }
        // Its price is the middle of the two agencies' prices.
        Assert.Equal((3, 160000.0), (I((await All("EUR"))["homes"]), (await All("EUR"))["median"]!.GetValue<double>()));
        (await Answer(op, ("homes-a", "1"), ("homes-b", "x"), "different")).EnsureSuccessStatusCode();
        Assert.Equal(4, I((await All("EUR"))["homes"]));
        // Taking the answers back gives the first homes again.
        (await Answer(op, ("homes-a", "1"), ("homes-b", "x"), null)).EnsureSuccessStatusCode();
        (await Answer(op, ("homes-a", "2"), ("homes-b", "y"), null)).EnsureSuccessStatusCode();
        Assert.True(JsonNode.DeepEquals(sale, await All("EUR")));

        // The next day one agency changes its price first: the link stays, the model is sent back, and the other
        // agency's listings stay in the count until it is read.
        await Read("homes-a", 2, "succeeded", a[0] with { Price = "90000" }, a[1], a[3]);
        await Match();
        Assert.NotNull(Api.Matching.Requests[^1]["model"]);
        sale = await All("EUR");
        Assert.Equal((3, 4), (I(sale["homes"]), I(sale["listings"])));
        Assert.Equal(1, I((await Market("EUR"))["sharedHomes"]));

        // A read that stopped halfway does not make listings look gone.
        await Read("homes-a", 3, "failed", a[0]);
        await Match();
        Assert.Equal(4, I((await All("EUR"))["listings"]));

        // Without fbmcp-ml the homes known so far stay, and the market says why it waits.
        Api.Matching.Down = true;
        await Read("homes-b", 4, "succeeded", new Ad("x", "50", "100000"));
        await Match();
        Api.Matching.Down = false;
        market = await Market("EUR");
        Assert.True(market["waiting"]!.GetValue<bool>());
        Assert.NotNull(market["note"]);
        Assert.Equal(1, I(market["sharedHomes"]));
    }

    [Fact]
    public async Task Only_operators_see_single_adverts()
    {
        using HttpClient viewer = Api.PortalClient("viewer"), op = Api.PortalClient("operator");
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/v1/homes/pairs?market=EUR")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Answer(viewer, ("a", "1"), ("b", "2"), "same")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await op.GetAsync("/api/v1/homes/pairs?market=EUR&state=possible")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await op.GetAsync("/api/v1/homes/pairs?market=EUR&state=all")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Answer(op, ("a", "1"), ("b", "2"), "same")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Answer(op, ("a", "1"), ("b", "2"), "maybe")).StatusCode);
    }
}

/// <summary>What homes are offered for by area, in a city without a register.</summary>
public class AskingPriceTests(HomesApi api) : HomesBase(api)
{
    private static double D(JsonNode? n) => n!.GetValue<double>();

    [Fact]
    public async Task Areas_and_similar_homes_come_from_the_adverts_online_now()
    {
        const string thessaloniki = "Thessaloniki - Suburbs";
        int n = 0;
        IEnumerable<Ad> Times(int count, Ad ad) => Enumerable.Range(0, count).Select(_ => ad with { Id = $"t{++n}", Size = $"{100 + (n * 0.01):0.00}", Region = thessaloniki });
        await Agency("asked-a", "EUR");
        await Read("asked-a", 1, "succeeded",
        [
            // Two spellings of one area, one with the neighbourhood where the area says too little.
            .. Times(6, new Ad("", "", "200000", Area: "Pefka")), .. Times(6, new Ad("", "", "200000", Area: "Thessaloniki", Near: "PÉVKA")),
            .. Times(9, new Ad("", "", "300000", Area: "Thermi")), .. Times(2, new Ad("", "", "900000", Area: "Nowhere")),
            // An area nobody listed, in two spellings, and homes that name only the city.
            .. Times(8, new Ad("", "", "150000", Area: "Nea Agnosti")), .. Times(3, new Ad("", "", "150000", Area: "NÉA ÁGNOSTI")), .. Times(1, new Ad("", "", "1", Area: "Thessaloniki")),
            .. Times(3, new Ad("", "", "90000", Type: "Studio", Area: "Pefka", Beds: "1")), .. Times(4, new Ad("", "", "500000", Type: "Building plot", Area: "Pefka")),
            .. Times(10, new Ad("", "", "800", "rent", Area: "Evosmos", Period: "Monthly")), .. Times(2, new Ad("", "", "400", "rent", Area: "Evosmos", Period: "Weekly")),
        ]);
        await Match();
        using HttpClient c = Api.PortalClient("viewer");

        JsonArray cities = (await c.GetFromJsonAsync<JsonArray>("/api/v1/homes/places"))!;
        Assert.Equal(["dubai", "athens", "thessaloniki"], cities.Select(x => x!["id"].S()));
        Assert.Equal((true, 1), (cities[2]!["asking"]!.GetValue<bool>(), cities[2]!["kinds"]!.AsArray().Count));
        Assert.False(cities[0]!["asking"]!.GetValue<bool>());

        async Task<JsonObject[]> Areas(string more) =>
            [.. (await c.GetFromJsonAsync<JsonObject>("/api/v1/homes/areas?city=thessaloniki" + more))!["areas"]!.AsArray().Select(a => a!.AsObject())];
        JsonObject[] areas = await Areas("");
        Assert.Equal(["Pefka", "Nea Agnosti", "Thermi", "Nowhere", "Other areas"], areas.Select(a => a["name"].S()));
        Assert.Equal((15, 200000.0), (I(areas[0]["homes"]), D(areas[0]["median"])));
        Assert.InRange(D(areas[0]["rate"]), 1_980, 2_000);
        // Nine homes are too few for a figure, and homes that name no area never have one.
        Assert.Null(areas[2]["median"]);
        // An area that is in no list has its figures too, and no place on the map.
        Assert.Equal((11, 150000.0), (I(areas[1]["homes"]), D(areas[1]["median"])));
        Assert.Null(areas[1]["placeId"]);
        Assert.Null(areas[4]["rate"]);
        Assert.Equal(3, I((await Areas("&bedrooms=0")).Single()["homes"]));
        Assert.Empty(await Areas("&type=house"));
        Assert.Equal((10, 9600.0), (I((await Areas("&kind=rent"))[0]["homes"]), D((await Areas("&kind=rent"))[0]["median"])));

        async Task<JsonObject> Compare(object home)
        {
            using HttpResponseMessage r = await c.PostAsJsonAsync("/api/v1/homes/compare", home);
            Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
            return (await r.Content.ReadFromJsonAsync<JsonObject>())!;
        }
        JsonObject own = await Compare(new { placeId = "thessaloniki/pefka", type = "apartment", bedrooms = 2, size = 95, since = "2020-01-01" });
        Assert.Equal(("size", 12, true), (own["sale"]!["level"].S(), I(own["sale"]!["homes"]), own["asking"]!.GetValue<bool>()));
        Assert.Equal(("city", 9600.0), (own["rent"]!["level"].S(), D(own["rent"]!["median"])));
        Assert.Null(own["since"]);
        Assert.Equal("type", (await Compare(new { placeId = "thessaloniki/pefka", type = "apartment", bedrooms = 0 }))["sale"]!["level"].S());
        Assert.Null((await Compare(new { placeId = "thessaloniki/pefka", type = "house" }))["sale"]);
    }
}
