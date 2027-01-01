// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.Core.Agents;

/// <summary>Who an agent token belongs to.</summary>
internal sealed record AgentPrincipal(string AgentId, bool Disabled);

/// <summary>
/// Agent tokens: 32 random bytes, shown once. Only the SHA-256 of the token is stored.
/// </summary>
internal sealed class CredentialService(FbmcpDbContext db, TimeProvider time)
{
    private const string TokenPrefix = "fbc_";
    private const int MaxCacheEntries = 4096;
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan LastUsedInterval = TimeSpan.FromMinutes(1);
    private static readonly ConcurrentDictionary<string, CachedCredential> Cache = new(StringComparer.Ordinal);

    private sealed record CachedCredential(
        Guid CredentialId, string AgentId, bool Disabled, DateTimeOffset? ExpiresAt, DateTimeOffset LastUsedAt, DateTimeOffset CachedAt);

    /// <summary>How long a new agent token lasts when the admin does not say.</summary>
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromDays(90);

    /// <summary>The longest an agent token may last.</summary>
    public static readonly TimeSpan MaxLifetime = TimeSpan.FromDays(365);

    public async Task<(AgentCredential Credential, string Token)?> CreateAsync(
        string agentId, string name, DateTimeOffset? expiresAt, string createdBy, CancellationToken ct)
    {
        if (!await db.Agents.AnyAsync(a => a.Id == agentId, ct))
        {
            return null;
        }
        string token = TokenPrefix + Base64Url(RandomNumberGenerator.GetBytes(32));
        var credential = new AgentCredential
        {
            Id = Guid.NewGuid(),
            AgentId = agentId,
            Name = name,
            TokenHash = Hash(token),
            TokenPrefix = token[..8],
            CreatedAt = time.GetUtcNow(),
            CreatedBy = createdBy,
            ExpiresAt = expiresAt,
        };
        db.AgentCredentials.Add(credential);
        await db.SaveChangesAsync(ct);
        return (credential, token);
    }

    public async Task<bool> RevokeAsync(Guid id, CancellationToken ct)
    {
        DateTimeOffset now = time.GetUtcNow();
        bool revoked = await db.AgentCredentials.Where(c => c.Id == id && c.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.RevokedAt, now), ct) > 0;
        if (revoked)
        {
            EvictCredential(id);
        }
        return revoked;
    }

    /// <summary>Whether a token has the form of an agent token. It says nothing about whether the token is good.</summary>
    public static bool IsAgentToken(string? token) => token is not null && token.StartsWith(TokenPrefix, StringComparison.Ordinal);

    /// <summary>The agent a live token belongs to, or null for an unknown, revoked or expired token.</summary>
    public async Task<AgentPrincipal?> AuthenticateAsync(string token, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 512)
        {
            return null;
        }
        byte[] hash = Hash(token);
        string cacheKey = Convert.ToHexString(hash);
        DateTimeOffset now = time.GetUtcNow();

        if (Cache.TryGetValue(cacheKey, out CachedCredential? cached))
        {
            bool fresh = now >= cached.CachedAt && now - cached.CachedAt < CacheTtl;
            bool notExpired = cached.ExpiresAt is null || cached.ExpiresAt > now;
            if (fresh && notExpired)
            {
                if (now - cached.LastUsedAt > LastUsedInterval)
                {
                    await db.AgentCredentials.Where(c => c.Id == cached.CredentialId)
                        .ExecuteUpdateAsync(s => s.SetProperty(c => c.LastUsedAt, now), ct);
                    Cache[cacheKey] = cached with { LastUsedAt = now };
                }
                return new AgentPrincipal(cached.AgentId, cached.Disabled);
            }
            Cache.TryRemove(cacheKey, out _);
        }

        var found = await db.AgentCredentials.AsNoTracking()
            .Where(c => c.TokenHash == hash && c.RevokedAt == null && (c.ExpiresAt == null || c.ExpiresAt > now))
            .Join(db.Agents, c => c.AgentId, a => a.Id,
                (c, a) => new { CredentialId = c.Id, c.ExpiresAt, c.LastUsedAt, AgentId = a.Id, a.Disabled })
            .FirstOrDefaultAsync(ct);
        if (found is null)
        {
            return null;
        }
        DateTimeOffset effectiveLastUsed;
        if (found.LastUsedAt is null || now - found.LastUsedAt > LastUsedInterval)
        {
            await db.AgentCredentials.Where(c => c.Id == found.CredentialId)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.LastUsedAt, now), ct);
            effectiveLastUsed = now;
        }
        else
        {
            effectiveLastUsed = found.LastUsedAt.Value;
        }
        if (Cache.Count >= MaxCacheEntries)
        {
            Cache.Clear();
        }
        Cache[cacheKey] = new CachedCredential(found.CredentialId, found.AgentId, found.Disabled, found.ExpiresAt, effectiveLastUsed, now);
        return new AgentPrincipal(found.AgentId, found.Disabled);
    }

    internal static void EvictAgent(string agentId)
    {
        foreach (KeyValuePair<string, CachedCredential> kv in Cache)
        {
            if (string.Equals(kv.Value.AgentId, agentId, StringComparison.Ordinal))
            {
                Cache.TryRemove(kv.Key, out _);
            }
        }
    }

    private static void EvictCredential(Guid credentialId)
    {
        foreach (KeyValuePair<string, CachedCredential> kv in Cache)
        {
            if (kv.Value.CredentialId == credentialId)
            {
                Cache.TryRemove(kv.Key, out _);
            }
        }
    }

    internal static byte[] Hash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
