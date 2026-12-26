// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

// Fills a city's place list with every place OpenStreetMap knows there (docs/features/homes.md). Run it from the
// repository's root: dotnet run --project tools/PlaceLists -- build|check athens [answer.json]
//   build  adds the places that are missing and writes src/Fbmcp.Api.Core/Homes/Places/{city}.json
//   check  hides each place of the list and says whether its names alone find it again; writes nothing
// Entries that are already in the list always win: their id, name and position never change.
// A register names every area of its city itself, so for such a city only missing positions are filled in.

using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fbmcp.Api.Core.Homes;

const double Same = 3; // km: closer places of one name are one place.
var queries = new Dictionary<string, (string Area, string Box)>
{
    ["athens"] = ("\"ISO3166-2\"=\"GR-I\"", "37.6,23.15,38.35,24.1"),
    ["thessaloniki"] = ("\"admin_level\"=\"6\"][\"name\"~\"Θεσσαλονίκης\"", "40.25,22.55,40.9,23.35"),
    ["dubai"] = ("\"ISO3166-2\"=\"AE-DU\"", "24.6,54.85,25.4,55.7"),
};
// The clearest kind first. Localities (fields, hills) and stations only answer the check.
string[] kinds = ["city", "town", "suburb", "quarter", "neighbourhood", "village", "hamlet"];

if (args is not ([("build" or "check"), _] or [("build" or "check"), _, _]) || !queries.TryGetValue(args[1], out (string Area, string Box) query))
{
    Console.Error.WriteLine($"Usage: build|check {string.Join('|', queries.Keys)} [answer.json]");
    return 1;
}
// Parts of names that say it is no place of its own: "Kolonaki District" is Kolonaki, which has another name or entry.
string[] notPlaces = ["District", "Municipal Unit", "Synoikia", "Συνοικία", "Οικισμός", "Camp", "Κατασκήνωση", "ΚΑΑΥ", "KAAY", "Στρατόπεδο", "Δημοτική Ενότητα"];
string file = $"src/Fbmcp.Api.Core/Homes/Places/{args[1]}.json";
JsonObject city = JsonNode.Parse(await File.ReadAllTextAsync(file))!.AsObject();
string? spelling = (string?)city["spelling"];
string Fold(string name) => PlaceNames.Fold(name, spelling);
HashSet<string> wide = [.. city["wide"]?.AsArray().Select(w => Fold((string)w!)) ?? []];

List<Spot> found = [.. (args.Length > 2 ? Read(await File.ReadAllTextAsync(args[2])) : Read(await AskAsync())).Where(s => !s.Names.Any(n => wide.Contains(Fold(n))))];
return args[0] == "check" ? Check() : await BuildAsync();

async Task<string> AskAsync()
{
    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(100) };
    http.DefaultRequestHeaders.UserAgent.ParseAdd("place-list-builder/1.0");
    using var body = new FormUrlEncodedContent([new("data",
        $"[out:json][timeout:90];area[{query.Area}]->.a;nwr[\"place\"~\"^({string.Join('|', kinds)})$\"][\"name\"](area.a)({query.Box});out center tags;")]);
    using HttpResponseMessage answer = await http.PostAsync(new Uri("https://overpass-api.de/api/interpreter"), body);
    answer.EnsureSuccessStatusCode();
    return await answer.Content.ReadAsStringAsync();
}

List<Spot> Read(string json)
{
    var list = new List<Spot>();
    foreach (JsonNode? e in JsonNode.Parse(json)!["elements"]!.AsArray())
    {
        JsonObject tags = e!["tags"]!.AsObject();
        JsonNode at = e["center"] ?? e;
        string[] all = ["name:en", "int_name", "name", "name:el", "alt_name", "alt_name:en", "official_name", "official_name:en"];
        string[] names = [.. all.SelectMany(k => ((string?)tags[k] ?? "").Split([';', '/'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)).Distinct()
            .Where(n => !notPlaces.Any(n.Contains))];
        if (names.Length > 0) list.Add(new Spot(names, (string?)tags["place"] ?? "station", (double)at["lat"]!, (double)at["lon"]!));
    }
    return [.. list.OrderBy(s => Array.IndexOf(kinds, s.Kind) is >= 0 and var i ? i : 99)];
}

static double Km(double lat, double lon, double lat2, double lon2)
{
    double y = (lat - lat2) * 111.2, x = (lon - lon2) * 111.2 * Math.Cos(lat * Math.PI / 180);
    return Math.Sqrt((x * x) + (y * y));
}

int Check()
{
    foreach ((string what, Func<Spot, bool> take) in new (string, Func<Spot, bool>)[]
    {
        ("places", s => kinds.Contains(s.Kind)), ("and localities", s => s.Kind != "station"), ("and stations", s => s.Kind != "locality"),
    })
    {
        ILookup<string, Spot> index = found.Where(take).SelectMany(s => s.Names.Select(n => (Key: Fold(n), Spot: s))).Distinct().ToLookup(x => x.Key, x => x.Spot);
        List<string> wrong = [], unclear = [], none = [];
        int right = 0, names = 0;
        foreach (JsonNode? p in city["places"]!.AsArray())
        {
            if (p!["lat"] is null) continue;
            foreach (string name in new[] { (string)p["name"]! }.Concat(p["also"]?.AsArray().Select(a => (string)a!) ?? []).DistinctBy(Fold))
            {
                names++;
                List<Spot> hits = [];
                foreach (Spot s in index[Fold(name)])
                {
                    if (!hits.Exists(h => Km(h.Lat, h.Lon, s.Lat, s.Lon) < Same)) hits.Add(s);
                }
                double off = hits.Count == 1 ? Km(hits[0].Lat, hits[0].Lon, (double)p["lat"]!, (double)p["lon"]!) : 0;
                if (hits.Count == 0) none.Add(name);
                else if (hits.Count > 1) unclear.Add(name);
                else if (off > Same) wrong.Add($"{name} ({off:0.0} km, {hits[0].Kind})");
                else right++;
            }
        }
        Console.WriteLine($"{args[1]}, {what}: {names} names, right {right}, wrong {wrong.Count}, unclear {unclear.Count}, not found {none.Count}\n  wrong: {string.Join("; ", wrong)}\n  unclear: {string.Join("; ", unclear)}\n  not found: {string.Join("; ", none)}");
    }
    return 0;
}

async Task<int> BuildAsync()
{
    JsonArray places = city["places"]!.AsArray();
    var ids = places.Select(p => (string)p!["id"]!).ToHashSet();
    var byName = new Dictionary<string, List<JsonObject>>();
    void Know(JsonObject p)
    {
        foreach (string key in new[] { (string)p["name"]!, (string)p["register"]! }.Concat(p["also"]?.AsArray().Select(a => (string)a!) ?? []).Select(Fold).Distinct())
        {
            if (!byName.TryGetValue(key, out List<JsonObject>? list)) byName[key] = list = [];
            list.Add(p);
        }
    }
    foreach (JsonNode? p in places) Know(p!.AsObject());
    bool register = city["adverts"] is null;
    var fresh = new List<JsonObject>();
    var towns = new HashSet<JsonObject>();
    var before = places.Select(p => p!.AsObject()).ToHashSet();
    int added = 0, placed = 0;
    List<string> twice = [];
    foreach (Spot s in found.Where(s => kinds.Contains(s.Kind)))
    {
        List<JsonObject> known = [.. s.Names.SelectMany(n => byName.GetValueOrDefault(Fold(n)) ?? []).Distinct()];
        if (known.Exists(p => p["lat"] is not null && Km((double)p["lat"]!, (double)p["lon"]!, s.Lat, s.Lon) < Same)) continue;
        if (known.Find(p => p["lat"] is null) is { } lost && found.Count(o => o.Names.Any(n => s.Names.Select(Fold).Contains(Fold(n)))) == 1)
        {
            (lost["lat"], lost["lon"]) = (Math.Round(s.Lat, 4), Math.Round(s.Lon, 4));
            placed++;
            continue;
        }
        // A namesake of a place that was in the list means that place.
        if (register || known.Exists(before.Contains)) continue;
        // One way of writing for all: OpenStreetMap has Agios, Aghios and Ayios.
        string name = PlaceNames.Latin(spelling == PlaceNames.Greek ? s.Names.FirstOrDefault(n => n.Any(c => c > 'ʯ')) ?? s.Names[0] : s.Names[0]);
        if (name.Any(c => c > 'ʯ')) continue;
        string slug = args[1] + "/" + string.Join('-', PlaceNames.Latin(name).ToLowerInvariant().Split([' ', '-', '\'', '.', ',', '(', ')'], StringSplitOptions.RemoveEmptyEntries));
        string id = slug;
        for (int n = 2; !ids.Add(id); n++) id = $"{slug}-{n}";
        // Names that say nothing new are left out.
        string[] also = [.. s.Names.Where(n => n != name && (Fold(n) != Fold(name) || n.Any(c => c > 'ʯ'))).DistinctBy(n => (Fold(n), n.Any(c => c > 'ʯ')))];
        var place = new JsonObject { ["id"] = id, ["name"] = name, ["register"] = id == slug ? name : id };
        if (also.Length > 0) place["also"] = new JsonArray([.. also.Select(a => (JsonNode)a)]);
        (place["lat"], place["lon"]) = (Math.Round(s.Lat, 4), Math.Round(s.Lon, 4));
        places.Add(place);
        Know(place);
        fresh.Add(place);
        if (s.Kind is "city" or "town" or "suburb") towns.Add(place);
        added++;
    }
    // Two places of one name say near what they are. The bare name stays as another one, so an advert that says no more fits
    // both. Only when one of them is a town of its own does the bare name mean that one.
    foreach (IGrouping<string, JsonObject> g in fresh.GroupBy(p => Fold((string)p["name"]!)).Where(g => g.Count() > 1).ToList())
    {
        JsonObject? town = g.Count(towns.Contains) == 1 ? g.First(towns.Contains) : null;
        foreach (JsonObject p in g.Where(p => p != town))
        {
            string bare = (string)p["name"]!;
            JsonObject near = before.Where(b => b["lat"] is not null).MinBy(b => Km((double)b["lat"]!, (double)b["lon"]!, (double)p["lat"]!, (double)p["lon"]!))!;
            p["name"] = $"{bare} ({near["name"]})";
            if (town is null) p["also"] = new JsonArray([bare, .. p["also"]?.AsArray().Select(a => a!.DeepClone()) ?? []]);
            else p.Remove("also");
            twice.Add((string)p["name"]!);
        }
    }
    foreach (JsonObject p in fresh.GroupBy(p => (string)p["name"]!).SelectMany(g => g.Skip(1)).ToList())
    {
        places.Remove(p);
        added--;
    }
    var options = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    // One line per place and per piece of coast, so a change is easy to read.
    IEnumerable<string> parts = city.Select(p => $"  \"{p.Key}\": " + (p.Key is "outline" or "places"
        ? "[\n" + string.Join(",\n", p.Value!.AsArray().Select(x => "    " + x!.ToJsonString(options))) + "\n  ]" : p.Value!.ToJsonString(options)));
    await File.WriteAllTextAsync(file, "{\n" + string.Join(",\n", parts) + "\n}\n");
    Console.WriteLine($"{args[1]}: {places.Count} places, {added} added, {placed} got a position, still without one {places.Count(p => p!["lat"] is null)}, one name twice: {string.Join("; ", twice)}");
    return 0;
}

internal sealed record Spot(string[] Names, string Kind, double Lat, double Lon);
