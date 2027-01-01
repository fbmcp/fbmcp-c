// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Fbmcp.Api.Core.Portal;

/// <summary>The portal user behind a request (Keycloak sub and preferred_username).</summary>
internal sealed record PortalUser(string Id, string Name);

/// <param name="Entries">How many entries were checked.</param>
/// <param name="Last">The number and the seal of the newest one. Kept elsewhere, they show when the newest entries go missing.</param>
/// <param name="ProblemAt">The number of the first entry that is not as it was written.</param>
/// <param name="Problem">What is wrong with it.</param>
internal sealed record ActivityCheck(long Entries, long Last, string Seal, long? ProblemAt, string? Problem);

/// <summary>
/// What portal users changed, kept in portal_actions. The caller must never pass a token value or a `sets` value.
/// The entries are sealed one after the other (<see cref="ActionSeal"/>).
/// </summary>
internal sealed class PortalActionLog(FbmcpDbContext db, TimeProvider time, ActionSeal seal)
{
    public async Task RecordAsync(PortalUser user, string action, string targetType, string targetId, JsonObject? data, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(user);
        await using IDbContextTransaction? tx = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
        PortalActionChain chain = await LockAsync(ct);
        // The database orders the details its own way, and the seal is about what will be read again.
        string? json = data?.ToJsonString();
        string? details = json is null ? null : (await db.Database.SqlQuery<string>($"SELECT CAST({json} AS jsonb)::text AS \"Value\"").ToListAsync(ct))[0];
        DateTimeOffset now = time.GetUtcNow();
        var entry = new PortalAction
        {
            Seq = chain.Seq + 1,
            // The database keeps no finer time.
            Time = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond)),
            UserId = user.Id,
            UserName = user.Name,
            Action = action,
            TargetType = targetType,
            TargetId = targetId,
            Data = details,
        };
        seal.Put(entry, chain.Seal);
        db.PortalActions.Add(entry);
        await db.SaveChangesAsync(ct);
        await db.PortalActionChain.ExecuteUpdateAsync(s => s.SetProperty(c => c.Seq, entry.Seq.Value).SetProperty(c => c.Seal, entry.Seal!), ct);
        if (tx is not null)
        {
            await tx.CommitAsync(ct);
        }
    }

    /// <summary>Deletes the entries from before a day, oldest first, and notes up to where.</summary>
    public async Task<int> DeleteBeforeAsync(DateTimeOffset before, int most, CancellationToken ct)
    {
        await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(ct);
        PortalActionChain chain = await LockAsync(ct);
        // The trigger of this table lets only this setting delete.
        await db.Database.ExecuteSqlAsync($"SELECT set_config('fbmcpc.retention', 'on', true)", ct);
        long first = chain.DeletedThrough + 1;
        long through = Math.Min(chain.DeletedThrough + most, await db.PortalActions.Where(a => a.Seq != null && a.Time >= before).MinAsync(a => a.Seq, ct) - 1 ?? chain.Seq);
        int n = await db.Database.ExecuteSqlAsync($"DELETE FROM portal_actions WHERE seq BETWEEN {first} AND {through}", ct);
        if (n > 0)
        {
            string note = seal.Deleted(through);
            await db.PortalActionChain.ExecuteUpdateAsync(s => s.SetProperty(c => c.DeletedThrough, through).SetProperty(c => c.DeletedSeal, note), ct);
        }
        // Entries from before there were seals.
        n += await db.Database.ExecuteSqlAsync($"DELETE FROM portal_actions WHERE ctid IN (SELECT ctid FROM portal_actions WHERE seq IS NULL AND time < {before} LIMIT {most})", ct);
        await tx.CommitAsync(ct);
        return n;
    }

    /// <summary>Reads every entry and compares it with its seal.</summary>
    public async Task<ActivityCheck> CheckAsync(CancellationToken ct)
    {
        // One picture of the table, also while somebody adds to it.
        await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        PortalActionChain chain = await db.PortalActionChain.AsNoTracking().SingleAsync(ct);
        long entries = 0, next = chain.DeletedThrough + 1;
        string previous = chain.DeletedThrough == 0 ? AuditGenesis.Hash : "";
        ActivityCheck Wrong(long at, string why) => new(entries, chain.Seq, chain.Seal, at, why);

        if (chain.DeletedThrough > 0 && !ActionSeal.Same(chain.DeletedSeal, seal.Deleted(chain.DeletedThrough)))
        {
            return Wrong(next, "the note about deleted old entries was changed");
        }
        await foreach (PortalAction a in db.PortalActions.AsNoTracking().Where(a => a.Seq != null).OrderBy(a => a.Seq).AsAsyncEnumerable().WithCancellation(ct))
        {
            if (a.Seq != next)
            {
                return Wrong(next, "it is missing");
            }
            if (seal.Problem(a) is { } problem)
            {
                return Wrong(next, problem);
            }
            if (previous.Length > 0 && a.Previous != previous)
            {
                return Wrong(next, "it does not follow the one before");
            }
            previous = a.Seal!;
            entries++;
            next++;
        }
        if (next != chain.Seq + 1 || (entries > 0 && previous != chain.Seal))
        {
            return Wrong(next, "the newest entries are missing");
        }
        // Entries without a seal are older than all with one.
        long? sealedSince = await db.PortalActions.Where(a => a.Seq != null).MinAsync(a => (long?)a.Id, ct);
        if (await db.PortalActions.AnyAsync(a => a.Seq == null && a.Id > sealedSince, ct))
        {
            return Wrong(next, "there is an entry that nobody sealed");
        }
        return new ActivityCheck(entries, chain.Seq, chain.Seal, null, null);
    }

    // Whoever adds an entry waits for the one before.
    private async Task<PortalActionChain> LockAsync(CancellationToken ct) =>
        (await db.PortalActionChain.FromSql($"SELECT * FROM portal_action_chain FOR UPDATE").AsNoTracking().ToListAsync(ct)).Single();
}
