// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fbmcp.Api.Core.Json;
using Fbmcp.Api.Core.Runs;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.Core.Audit;

/// <summary>
/// The off-machine copy of each agent's audit trail, with its hash chain checked (docs/features/audit.md).
/// The MAC is kept but not checked: the key stays on the agent's machine.
/// </summary>
internal sealed class AuditChainService(FbmcpDbContext db, TimeProvider time)
{
    /// <summary>Stores what chains on, and returns the highest seq up to which every entry is present and chained.</summary>
    public async Task<long> AcceptAsync(string agentId, IReadOnlyList<JsonObject> entries, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entries);
        DateTimeOffset now = time.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO audit_chains (agent_id, verified_through_seq, last_hash, updated_at)
            VALUES ({agentId}, 0, {AuditGenesis.Hash}, {now}) ON CONFLICT DO NOTHING
            """, ct);
        AuditChain chain = (await db.AuditChains.FromSql($"SELECT * FROM audit_chains WHERE agent_id = {agentId} FOR UPDATE").ToListAsync(ct)).First();

        var parsed = new List<(long Seq, JsonObject Entry)>();
        foreach (JsonObject e in entries)
        {
            if (JsonValues.Long(e["seq"]) is { } seq)
            {
                parsed.Add((seq, e));
            }
        }
        parsed.Sort((a, b) => a.Seq.CompareTo(b.Seq));

        long[] earlier = parsed.Where(p => p.Seq <= chain.VerifiedThroughSeq).Select(p => p.Seq).ToArray();
        Dictionary<long, string> stored = earlier.Length == 0 ? [] : await db.AuditEntries.AsNoTracking()
            .Where(a => a.AgentId == agentId && earlier.Contains(a.Seq))
            .ToDictionaryAsync(a => a.Seq, a => a.Hash, ct);

        foreach ((long seq, JsonObject entry) in parsed)
        {
            if (chain.BrokenAtSeq is not null)
            {
                break; // A broken chain stays broken until an admin resolves it.
            }
            string? hash = JsonValues.String(entry["hash"]);
            if (seq <= chain.VerifiedThroughSeq)
            {
                // Sent again. Retention may have removed the stored copy; then there is nothing to compare.
                if (stored.TryGetValue(seq, out string? known) && known != hash)
                {
                    Break(chain, seq, "the entry was sent again with a different hash", now);
                }
                continue;
            }
            if (seq != chain.VerifiedThroughSeq + 1)
            {
                break; // A gap: the agent sends the missing entries again.
            }
            if (Check(entry, chain.LastHash) is { } problem)
            {
                Break(chain, seq, problem, now);
                break;
            }
            db.AuditEntries.Add(ToCopy(agentId, seq, entry, now));
            chain.VerifiedThroughSeq = seq;
            chain.LastHash = hash!;
            chain.UpdatedAt = now;
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return chain.VerifiedThroughSeq;
    }

    /// <summary>Why an entry does not chain onto <paramref name="previousHash"/>, or null when it does.</summary>
    internal static string? Check(JsonObject entry, string previousHash)
    {
        string? hash = JsonValues.String(entry["hash"]);
        string? prev = JsonValues.String(entry["prevHash"]);
        if (hash is null || prev is null || entry["type"] is null || entry["time"] is null || entry["data"] is not JsonObject)
        {
            return "the entry is missing seq, time, type, data, prevHash or hash";
        }
        if (CanonicalJson.Sha256Hex(CanonicalBody(entry)) != hash)
        {
            return "the entry's content does not match its hash";
        }
        if (prev != previousHash)
        {
            return "the entry's prevHash is not the previous entry's hash";
        }
        return null;
    }

    /// <summary>The bytes fbmcp-w hashes: the entry without hash and mac, keys sorted, compact.</summary>
    internal static byte[] CanonicalBody(JsonObject entry)
    {
        var body = (JsonObject)entry.DeepClone();
        body.Remove("hash");
        body.Remove("mac");
        return CanonicalJson.ToBytes(body);
    }

    private static AuditEntryCopy ToCopy(string agentId, long seq, JsonObject entry, DateTimeOffset now) => new()
    {
        AgentId = agentId,
        Seq = seq,
        Raw = CanonicalJson.ToText(entry),
        Hash = JsonValues.String(entry["hash"])!,
        PrevHash = JsonValues.String(entry["prevHash"])!,
        Type = Truncate(JsonValues.String(entry["type"]) ?? "", 64),
        Time = DateTimeOffset.TryParse(JsonValues.String(entry["time"]), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset t) ? t : now,
        RunId = JsonValues.String(entry["runId"]) is { } r && Ids.IsUlid(r) ? r : null,
        Actor = JsonValues.String(entry["actor"]) is { } a ? Truncate(a, 256) : null,
        ReceivedAt = now,
    };

    private static void Break(AuditChain chain, long seq, string reason, DateTimeOffset now)
    {
        chain.BrokenAtSeq = seq;
        chain.BrokenReason = reason;
        chain.BrokenAt = now;
        chain.UpdatedAt = now;
    }

    /// <summary>
    /// An admin marks a broken chain as looked at. Checking goes on from the last good entry, so the
    /// agent's next batch from there is accepted if it chains.
    /// </summary>
    public async Task<bool> ResolveAsync(string agentId, CancellationToken ct)
    {
        DateTimeOffset now = time.GetUtcNow();
        return await db.AuditChains.Where(c => c.AgentId == agentId && c.BrokenAtSeq != null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(c => c.BrokenAtSeq, (long?)null)
                .SetProperty(c => c.BrokenReason, (string?)null)
                .SetProperty(c => c.BrokenAt, (DateTimeOffset?)null)
                .SetProperty(c => c.UpdatedAt, now), ct) > 0;
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];

    internal static JsonObject? ParseLine(string line) =>
        JsonNode.Parse(line, documentOptions: new JsonDocumentOptions { AllowTrailingCommas = false }) as JsonObject;
}
