// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fbmcp.Api.Core.Configs;
using Fbmcp.Api.Core.Dedupe;
using Fbmcp.Api.Core.Ml;
using Fbmcp.Api.Core.Segments;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Fbmcp.Api.Core.Homes;

/// <summary>A workflow with asking prices: one agency.</summary>
internal sealed record Agency(string Workflow, string Name, string Market);

/// <summary>What the home data of a workflow was read up to.</summary>
internal sealed record HomeRead(string Run, DateOnly Day);

/// <summary>
/// Finds the adverts of one home at several agencies (docs/features/homes.md). It copies the facts of each listing out of
/// the stored rows, asks fbmcp-ml which ones may be the same home, and gives each listing its home. The rows and their
/// totals are never changed. Without fbmcp-ml the homes known so far stay.
/// </summary>
internal sealed class HomeService(FbmcpDbContext db, Datasets datasets, MlClient ml, TimeProvider time, IOptions<HomesOptions> options)
{
    /// <summary>Brings every market up to date. Returns the markets that changed.</summary>
    public async Task<IReadOnlyList<string>> RunAsync(CancellationToken ct)
    {
        var changed = new List<string>();
        foreach (IGrouping<string, Agency> market in (await AgenciesAsync(ct)).GroupBy(a => a.Market, StringComparer.Ordinal))
        {
            if (await ReadAsync(market.Key, [.. market], ct) | await MatchAsync(market.Key, ct)) changed.Add(market.Key);
        }
        return changed;
    }

    /// <summary>The real-estate workflows whose dataset says <c>dashboard.role: listings</c>, with their currency as the market.</summary>
    public async Task<List<Agency>> AgenciesAsync(CancellationToken ct)
    {
        var list = new List<Agency>();
        foreach ((string id, JsonObject? dataset) in (await datasets.OfAsync(null, ct)).OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            if (dataset?["dashboard"] is not JsonObject dash || Presets.Of(dataset, id) != Presets.RealEstate || HomeFacts.Text(dash, "role") != "listings") continue;
            if (HomeFacts.Text(dash, "currency") is { Length: > 0 and <= 8 } market) list.Add(new Agency(id, id, market));
        }
        Dictionary<string, string> names = await db.Database
            .SqlQuery<NameRow>($"""
                SELECT DISTINCT ON (s.workflow) s.workflow AS "Workflow", so.terminal AS "Name"
                FROM row_segments s JOIN sources so ON so.source_key = s.source_key
                WHERE s.workflow = ANY({list.Select(a => a.Workflow).ToArray()}) AND s.rule = '' ORDER BY s.workflow, s.seg_id DESC
                """)
            .ToDictionaryAsync(x => x.Workflow, x => x.Name, ct);
        return [.. list.Select(a => names.GetValueOrDefault(a.Workflow) is { Length: > 0 } n ? a with { Name = n } : a)];
    }

    public static Dictionary<string, HomeRead> Reads(HomeMarket market) =>
        JsonSerializer.Deserialize<Dictionary<string, HomeRead>>(market.Reads) ?? [];

    /// <summary>Copies the listings of the days that are new since the last time. False when there are none.</summary>
    private async Task<bool> ReadAsync(string marketId, List<Agency> agencies, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(marketId, ct);
        HomeMarket market = await MarketAsync(marketId, ct);
        Dictionary<string, HomeRead> reads = Reads(market);
        bool any = false;
        foreach (Agency agency in agencies)
        {
            HomeRead? before = reads.GetValueOrDefault(agency.Workflow);
            // Complete reads with rows only: the looks between two reads end without any, and a read that stopped halfway
            // would make the listings it did not reach look gone.
            string? run = await db.Runs.AsNoTracking()
                .Where(r => r.WorkflowId == agency.Workflow && r.Dedupe == DedupeStates.Done && r.Status == "succeeded" && r.RowCount > 0).MaxAsync(r => (string?)r.RunId, ct);
            if (run is null || run == before?.Run) continue;
            DateOnly from = before?.Day ?? DateOnly.MinValue;
            List<DateOnly> days = await db.Database.SqlQuery<DateOnly>($"""
                SELECT DISTINCT s.event_day AS "Value" FROM row_segments s
                JOIN runs r ON r.run_id = s.run_id AND r.dedupe = 'done' AND r.status = 'succeeded'
                WHERE s.workflow = {agency.Workflow} AND s.rule = '' AND s.event_day >= {from} AND s.event_day > DATE '1970-01-01' ORDER BY 1
                """).ToListAsync(ct);
            if (days.Count == 0) continue;
            await CopyAsync(agency, days, ct);
            reads[agency.Workflow] = new HomeRead(run.TrimEnd(), days[^1]);
            any = true;
        }
        if (any)
        {
            market.Reads = JsonSerializer.Serialize(reads);
            market.Waiting = true;
            market.TriedAt = null;
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        db.ChangeTracker.Clear();
        return any;
    }

    private async Task CopyAsync(Agency agency, List<DateOnly> days, CancellationToken ct)
    {
        HashSet<string> personal = (await datasets.PersonalAsync([agency.Workflow], ct)).GetValueOrDefault(agency.Workflow) ?? [];
        string[] kept = [.. HomeFacts.Kept.Where(k => !personal.Contains(k))];
        Dictionary<string, HomeListing> known = await db.HomeListings.Where(l => l.Workflow == agency.Workflow).ToDictionaryAsync(l => l.ListingId, StringComparer.Ordinal, ct);
        var conn = (NpgsqlConnection)db.Database.GetDbConnection();
        // One day at a time, so a long history does not have to fit in memory.
        foreach (DateOnly day in days)
        {
            foreach (StoredSegment s in await StoredSegments.OfDaysAsync(conn, agency.Workflow, "", [day], [], ct))
            {
                for (int i = 0; i < s.Data.Count; i++)
                {
                    JsonObject attrs = s.Data.AttrsJson(i);
                    string id = HomeFacts.Text(attrs, "listing_id");
                    if (id.Length is 0 or > 256) continue;
                    var facts = new JsonObject();
                    foreach (string k in kept)
                    {
                        if (HomeFacts.Text(attrs, k) is { Length: > 0 } text) facts[k] = text;
                    }
                    if (!known.TryGetValue(id, out HomeListing? l))
                    {
                        known[id] = l = new HomeListing { Workflow = agency.Workflow, ListingId = id, Market = agency.Market, FirstDay = day, LastDay = day };
                        db.HomeListings.Add(l);
                    }
                    if (day < l.FirstDay) l.FirstDay = day;
                    if (day < l.LastDay) continue;
                    l.LastDay = day;
                    string json = facts.ToJsonString(Relaxed);
                    if (!SameFacts(l.Facts, facts)) l.Facts = json;
                }
            }
        }
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Asks fbmcp-ml about the listings that are online now. False when there was nothing to ask or it did not answer.</summary>
    private async Task<bool> MatchAsync(string marketId, CancellationToken ct)
    {
        DateTimeOffset now = time.GetUtcNow();
        HomeMarket? market = await db.HomeMarkets.AsNoTracking().FirstOrDefaultAsync(m => m.Market == marketId, ct);
        if (market is not { Waiting: true } || market.TriedAt > now.AddMinutes(-Math.Max(1, options.Value.RetryMinutes))) return false;

        List<HomeListing> online = await OnlineAsync(market, ct);
        var records = online.Select(l => new HomeRecord(l.Number, l.Workflow, Facts(l))).ToList();
        List<ScoredPair> pairs = [];
        string? model = market.Model, note = null;
        // Without two agencies that say enough about a home, every listing is a home by itself.
        if (records.Where(r => HomeMatch.IsComparable(r.Facts)).Select(r => r.Source).Distinct(StringComparer.Ordinal).Count() > 1)
        {
            MlCallResult answer = await AskAsync(records, model, ct);
            if (answer.StatusCode == (int)HttpStatusCode.UnprocessableEntity && model is not null)
            {
                // The model is from other fields: learn a new one.
                answer = await AskAsync(records, null, ct);
            }
            if (!answer.IsSuccess || answer.Body is null) note = answer.Error ?? "fbmcp-ml gave no answer.";
            else
            {
                pairs = HomeMatch.Pairs(answer.Body, online.ToDictionary(l => l.Number, l => l.Workflow));
                model = answer.Body["model"]?.ToJsonString() ?? model;
            }
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(marketId, ct);
        HomeMarket stored = await MarketAsync(marketId, ct);
        stored.TriedAt = now;
        stored.Note = note is { Length: > 300 } ? note[..300] : note;
        if (note is null)
        {
            // A read that ended meanwhile is matched in the next round.
            stored.Waiting = stored.Reads != market.Reads;
            if (stored.Waiting) stored.TriedAt = null;
            stored.MatchedAt = now;
            stored.Model = model;
            await StorePairsAsync(marketId, pairs, now, ct);
            await db.SaveChangesAsync(ct);
            await GroupAsync(marketId, ct);
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        db.ChangeTracker.Clear();
        return note is null;
    }

    private Task<MlCallResult> AskAsync(List<HomeRecord> records, string? model, CancellationToken ct) =>
        ml.PostAsync("v1/matching/link", HomeMatch.Request(records, model is null ? null : JsonNode.Parse(model)), ct);

    private async Task StorePairsAsync(string market, List<ScoredPair> pairs, DateTimeOffset now, CancellationToken ct)
    {
        Dictionary<(long, long), HomePair> known = await db.HomePairs.Where(p => p.Market == market).ToDictionaryAsync(p => (p.A, p.B), ct);
        foreach (ScoredPair s in pairs)
        {
            if (!known.TryGetValue((s.A, s.B), out HomePair? p))
            {
                p = new HomePair { A = s.A, B = s.B, Market = market };
                db.HomePairs.Add(p);
            }
            p.SeenAt = now;
            p.Probability = s.Probability;
            p.Bits = s.Bits;
            p.Caution = s.Caution;
            p.Reasons = s.Reasons;
            if (s.Same) p.JoinedAt ??= now;
        }
    }

    /// <summary>Gives every listing its home from the links and answers that are stored now.</summary>
    private async Task GroupAsync(string market, CancellationToken ct)
    {
        List<HomePair> pairs = await db.HomePairs.Where(p => p.Market == market).ToListAsync(ct);
        HashSet<long> linked = [.. pairs.Where(p => p.JoinedAt is not null || p.Answer == HomeGroups.Same).SelectMany(p => new[] { p.A, p.B })];
        List<HomeListing> listings = await db.HomeListings.Where(l => l.Market == market && (l.Home != null || linked.Contains(l.Number))).ToListAsync(ct);
        Dictionary<long, HomeAdvert> adverts = listings.Where(l => linked.Contains(l.Number))
            .ToDictionary(l => l.Number, l => new HomeAdvert(l.Number, l.Workflow, l.FirstDay, l.LastDay));
        (Dictionary<long, long> homes, List<(long A, long B)> refused) =
            HomeGroups.Of(adverts, pairs.Select(p => new HomeLink(p.A, p.B, p.JoinedAt is not null, p.Bits, p.Answer)));
        HashSet<long> shared = [.. homes.GroupBy(h => h.Value).Where(g => g.Count() > 1).Select(g => g.Key)];
        foreach (HomeListing l in listings)
        {
            l.Home = homes.TryGetValue(l.Number, out long home) && shared.Contains(home) ? home : null;
        }
        HashSet<(long, long)> no = [.. refused];
        foreach (HomePair p in pairs) p.Refused = no.Contains((p.A, p.B));
    }

    /// <summary>
    /// Stores a person's answer about two listings, or takes it back (null), and puts the homes together again. Returns
    /// null when a listing is unknown, both are the same one, or they are of two markets.
    /// </summary>
    public async Task<HomePair?> AnswerAsync((string Workflow, string Id) one, (string Workflow, string Id) two, string? answer, string by, CancellationToken ct)
    {
        List<HomeListing> found = await db.HomeListings.AsNoTracking()
            .Where(l => (l.Workflow == one.Workflow && l.ListingId == one.Id) || (l.Workflow == two.Workflow && l.ListingId == two.Id))
            .OrderBy(l => l.Number).ToListAsync(ct);
        if (found.Count != 2 || found[0].Market != found[1].Market) return null;
        string market = found[0].Market;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(market, ct);
        long a = found[0].Number, b = found[1].Number;
        HomePair? pair = await db.HomePairs.FirstOrDefaultAsync(p => p.A == a && p.B == b, ct);
        if (pair is null)
        {
            pair = new HomePair { A = a, B = b, Market = market };
            db.HomePairs.Add(pair);
        }
        pair.Answer = answer;
        pair.AnsweredBy = answer is null ? null : by;
        pair.AnsweredAt = answer is null ? null : time.GetUtcNow();
        await db.SaveChangesAsync(ct);
        await GroupAsync(market, ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return pair;
    }

    /// <summary>The listings that were online at their agency's latest read. One stays until its agency is read again.</summary>
    public async Task<List<HomeListing>> OnlineAsync(HomeMarket market, CancellationToken ct)
    {
        var list = new List<HomeListing>();
        foreach ((string workflow, HomeRead read) in Reads(market).OrderBy(r => r.Key, StringComparer.Ordinal))
        {
            list.AddRange(await db.HomeListings.AsNoTracking().Where(l => l.Workflow == workflow && l.LastDay == read.Day).ToListAsync(ct));
        }
        return [.. list.OrderBy(l => l.Number)];
    }

    public static JsonObject Facts(HomeListing l) => JsonNode.Parse(l.Facts) as JsonObject ?? [];

    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>jsonb gives keys back in another order, so texts are not compared.</summary>
    private static bool SameFacts(string stored, JsonObject facts) => JsonNode.DeepEquals(JsonNode.Parse(stored), facts);

    private Task<int> LockAsync(string market, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({"homes:" + market}, 0))", ct);

    private async Task<HomeMarket> MarketAsync(string id, CancellationToken ct)
    {
        HomeMarket? market = await db.HomeMarkets.FirstOrDefaultAsync(m => m.Market == id, ct);
        if (market is not null) return market;
        market = new HomeMarket { Market = id };
        db.HomeMarkets.Add(market);
        return market;
    }

    private sealed record NameRow(string Workflow, string Name);
}
