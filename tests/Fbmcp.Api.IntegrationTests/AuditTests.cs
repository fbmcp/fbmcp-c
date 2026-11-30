// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.IntegrationTests;

public class AuditTests(ApiFactory api) : IClassFixture<ApiFactory>
{
    private static List<JsonObject> Trail() =>
        File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "TestData", "audit", "fbmcp-w-trail.ndjson"))
            .Where(l => l.Length > 0).Select(l => (JsonObject)JsonNode.Parse(l)!).ToList();

    private static async Task<long> Ship(HttpClient c, string agent, IEnumerable<JsonObject> entries)
    {
        using HttpResponseMessage r = await c.PostAsJsonAsync("/audit/batches", new { agentId = agent, entries });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return (await r.Content.ReadFromJsonAsync<JsonObject>())!["acceptedThroughSeq"]!.GetValue<long>();
    }

    [Fact]
    public async Task A_real_trail_is_accepted_in_batches_and_stored_byte_for_byte()
    {
        using HttpClient a = await api.AgentClient("au-a");
        List<JsonObject> t = Trail();
        Assert.Equal(10, await Ship(a, "au-a", t.Take(10)));
        Assert.Equal(10, await Ship(a, "au-a", t.Take(10))); // Sent again.
        Assert.Equal(16, await Ship(a, "au-a", t.Skip(8))); // Overlapping.

        string[] lines = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "TestData", "audit", "fbmcp-w-trail.ndjson"));
        List<string> stored = await api.WithDb(db => db.AuditEntries.Where(e => e.AgentId == "au-a").OrderBy(e => e.Seq).Select(e => e.Raw).ToListAsync());
        Assert.Equal(lines.Where(l => l.Length > 0), stored);
    }

    [Fact]
    public async Task A_gap_stops_acceptance_until_the_missing_entries_come()
    {
        using HttpClient a = await api.AgentClient("au-gap");
        List<JsonObject> t = Trail();
        Assert.Equal(3, await Ship(a, "au-gap", t.Take(3)));
        Assert.Equal(3, await Ship(a, "au-gap", t.Skip(5).Take(3)));
        Assert.Equal(8, await Ship(a, "au-gap", t.Skip(3).Take(5)));
    }

    [Fact]
    public async Task A_changed_entry_breaks_the_chain_until_an_admin_resolves_it()
    {
        using HttpClient a = await api.AgentClient("au-bad");
        List<JsonObject> t = Trail();
        Assert.Equal(4, await Ship(a, "au-bad", t.Take(4)));
        JsonObject changed = (JsonObject)t[4].DeepClone();
        changed["actor"] = "mallory";
        Assert.Equal(4, await Ship(a, "au-bad", [changed, .. t.Skip(5)]));
        Assert.Equal(4, await Ship(a, "au-bad", t.Skip(4))); // Still broken: nothing more is accepted.

        AuditChain chain = await api.WithDb(db => db.AuditChains.AsNoTracking().FirstAsync(c => c.AgentId == "au-bad"));
        Assert.Equal(5, chain.BrokenAtSeq);
        Assert.Equal("the entry's content does not match its hash", chain.BrokenReason);

        using HttpClient admin = api.PortalClient("admin");
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync("/api/v1/audit/au-bad/resolve", null)).StatusCode);
        Assert.Equal(16, await Ship(a, "au-bad", t.Skip(4)));
        JsonObject activity = (await admin.GetFromJsonAsync<JsonObject>("/api/v1/activity?targetType=agent&targetId=au-bad"))!;
        Assert.Equal("audit.chain.resolved", activity["items"]![0]!["action"].S());
    }

    [Fact]
    public async Task Audit_copies_cannot_be_changed_in_the_database()
    {
        using HttpClient a = await api.AgentClient("au-ro");
        await Ship(a, "au-ro", Trail().Take(1));
        await Assert.ThrowsAnyAsync<Exception>(() => api.WithDb(db =>
            db.Database.ExecuteSqlRawAsync("UPDATE audit_entries SET actor = 'x' WHERE agent_id = 'au-ro'")));
        await Assert.ThrowsAnyAsync<Exception>(() => api.WithDb(db =>
            db.Database.ExecuteSqlRawAsync("DELETE FROM audit_entries WHERE agent_id = 'au-ro'")));
    }
}
