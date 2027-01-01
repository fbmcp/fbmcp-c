// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Text.Json;
using Fbmcp.Auth;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;

namespace Fbmcp.Api.IntegrationTests;

/// <summary>
/// fbmcp-a, in memory. It reads the signed test tokens the way fbmcp-a reads Keycloak's, and knows the names of
/// the users the dashboard tests share with.
/// </summary>
internal sealed class TestAuthApiClient(TimeProvider time) : AuthApiClient(
    new HttpClient { BaseAddress = new Uri("http://fbmcp-a.test") },
    new MemoryCache(new MemoryCacheOptions()),
    Options.Create(new AuthOptions
    {
        ServiceUrl = new Uri("http://fbmcp-a.test"),
        Audience = "fbmcp-c",
    }))
{
    public const string Secret = "fbmcp-c-tests-shared-secret";

    private static readonly Dictionary<string, string> Known = new(StringComparer.Ordinal)
    {
        ["user-alice"] = "alice",
        ["user-bob"] = "bob",
        ["user-carol"] = "carol",
        ["user-dave"] = "dave",
        ["user-nora"] = "nora",
        ["user-vic"] = "vic",
        ["user-edda"] = "edda",
        ["user-otto"] = "otto",
    };

    /// <summary>Every token fbmcp-a was asked about.</summary>
    public ConcurrentQueue<string> Asked { get; } = new();

    public override Task<AuthUser?> IntrospectAsync(string token, CancellationToken ct)
    {
        Asked.Enqueue(token);
        if (string.IsNullOrEmpty(token))
        {
            return Task.FromResult<AuthUser?>(null);
        }
        JsonWebToken jwt;
        try
        {
            jwt = new JsonWebToken(token);
        }
        catch (ArgumentException)
        {
            return Task.FromResult<AuthUser?>(null);
        }
        string sub = jwt.GetClaim("sub")?.Value ?? "";
        string name = jwt.GetClaim("preferred_username")?.Value is { Length: > 0 } n ? n : sub;
        var roles = new List<string>();
        string access = jwt.GetClaim("resource_access")?.Value ?? "";
        if (access.Length > 0)
        {
            using JsonDocument doc = JsonDocument.Parse(access);
            if (doc.RootElement.TryGetProperty("fbmcp-c", out JsonElement client)
                && client.TryGetProperty("roles", out JsonElement list) && list.ValueKind == JsonValueKind.Array)
            {
                roles.AddRange(list.EnumerateArray().Where(r => r.ValueKind == JsonValueKind.String).Select(r => r.GetString()!));
            }
        }
        return Task.FromResult<AuthUser?>(new AuthUser(sub, name, roles) { SignedInAt = time.GetUtcNow() });
    }

    public override Task<IReadOnlyList<AuthUserName>> UserNamesAsync(IReadOnlyCollection<string> userIds, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<AuthUserName>>([.. userIds
            .Where(Known.ContainsKey)
            .Distinct(StringComparer.Ordinal)
            .Select(id => new AuthUserName(id, Known[id]))]);
}
