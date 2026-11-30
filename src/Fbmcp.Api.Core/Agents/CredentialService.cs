// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.Core.Agents;

/// <summary>Who an agent token belongs to.</summary>
internal sealed record AgentPrincipal(string AgentId, bool Disabled);

/// <summary>
/// Agent tokens (Q3, docs/plan.md 5.1): 32 random bytes, shown once. Only the SHA-256 of the token is stored.
/// </summary>
internal sealed class CredentialService(FbmcpDbContext db, TimeProvider time)
{
    private const string TokenPrefix = "fbc_";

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
        return await db.AgentCredentials.Where(c => c.Id == id && c.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.RevokedAt, now), ct) > 0;
    }

    /// <summary>The agent a live token belongs to, or null for an unknown, revoked or expired token.</summary>
    public async Task<AgentPrincipal?> AuthenticateAsync(string token, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 512)
        {
            return null;
        }
        byte[] hash = Hash(token);
        DateTimeOffset now = time.GetUtcNow();
        var found = await db.AgentCredentials.AsNoTracking()
            .Where(c => c.TokenHash == hash && c.RevokedAt == null && (c.ExpiresAt == null || c.ExpiresAt > now))
            .Join(db.Agents, c => c.AgentId, a => a.Id, (c, a) => new { CredentialId = c.Id, c.LastUsedAt, AgentId = a.Id, a.Disabled })
            .FirstOrDefaultAsync(ct);
        if (found is null)
        {
            return null;
        }
        if (found.LastUsedAt is null || now - found.LastUsedAt > TimeSpan.FromMinutes(1))
        {
            await db.AgentCredentials.Where(c => c.Id == found.CredentialId).ExecuteUpdateAsync(s => s.SetProperty(c => c.LastUsedAt, now), ct);
        }
        return new AgentPrincipal(found.AgentId, found.Disabled);
    }

    internal static byte[] Hash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
