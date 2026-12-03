// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using System.Text.Json;
using Fbmcp.Api.Core.Portal;
using Microsoft.AspNetCore.Authentication.JwtBearer;

namespace Fbmcp.Api.Auth;

/// <summary>Keycloak settings (docs/features/auth.md).</summary>
internal sealed class KeycloakOptions
{
    public const string Section = "Keycloak";

    /// <summary>The realm URL, for example https://keycloak.example/realms/fbmcp.</summary>
    public string Authority { get; set; } = "";

    /// <summary>Optional backchannel OIDC discovery URL when the container network address differs from <see cref="Authority"/>.</summary>
    public string? MetadataAddress { get; set; }

    /// <summary>The audience of access tokens for this API.</summary>
    public string Audience { get; set; } = "fbmcp-c";

    /// <summary>The Keycloak client whose client roles are read; defaults to the audience.</summary>
    public string? ClientId { get; set; }

    public bool RequireHttpsMetadata { get; set; } = true;
}

internal static class KeycloakSetup
{
    public const string Scheme = "Keycloak";

    public static void Configure(JwtBearerOptions o, KeycloakOptions k)
    {
        o.MapInboundClaims = false;
        if (!string.IsNullOrEmpty(k.Authority))
        {
            o.Authority = k.Authority;
        }
        if (!string.IsNullOrEmpty(k.MetadataAddress))
        {
            o.MetadataAddress = k.MetadataAddress;
        }
        o.Audience = k.Audience;
        o.RequireHttpsMetadata = k.RequireHttpsMetadata;
        o.TokenValidationParameters.NameClaimType = Claims.UserName;
        o.TokenValidationParameters.RoleClaimType = Claims.Role;
        string client = string.IsNullOrEmpty(k.ClientId) ? k.Audience : k.ClientId;
        o.Events = new JwtBearerEvents
        {
            OnTokenValidated = ctx =>
            {
                if (ctx.Principal?.Identity is ClaimsIdentity id)
                {
                    foreach (string role in ClientRoles(id.FindFirst("resource_access")?.Value, client))
                    {
                        id.AddClaim(new Claim(Claims.Role, role));
                    }
                }
                return Task.CompletedTask;
            },
        };
    }

    /// <summary>The roles in resource_access.&lt;client&gt;.roles of a Keycloak access token.</summary>
    internal static IEnumerable<string> ClientRoles(string? resourceAccess, string client)
    {
        if (string.IsNullOrEmpty(resourceAccess))
        {
            return [];
        }
        try
        {
            using JsonDocument doc = JsonDocument.Parse(resourceAccess);
            if (doc.RootElement.TryGetProperty(client, out JsonElement c) && c.TryGetProperty("roles", out JsonElement roles)
                && roles.ValueKind == JsonValueKind.Array)
            {
                return roles.EnumerateArray().Where(r => r.ValueKind == JsonValueKind.String).Select(r => r.GetString()!).ToList();
            }
        }
        catch (JsonException)
        {
        }
        return [];
    }

    public static PortalUser User(ClaimsPrincipal p) =>
        new(p.FindFirstValue(Claims.Subject) ?? "", p.FindFirstValue(Claims.UserName) ?? p.FindFirstValue(Claims.Subject) ?? "unknown");
}
