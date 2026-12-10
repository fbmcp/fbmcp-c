// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using System.Text.Encodings.Web;
using Fbmcp.Api.Core.Agents;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Fbmcp.Api.Auth;

/// <summary>
/// Agent tokens (docs/features/auth.md): `Authorization: Bearer &lt;token&gt;` or `X-Api-Key: &lt;token&gt;`.
/// Unknown, revoked or expired: 401. A disabled agent authenticates, and the policy then answers 403.
/// </summary>
internal sealed class AgentTokenHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, CredentialService credentials)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "AgentToken";
    public const string ApiKeyHeader = "X-Api-Key";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        string? token = null;
        string auth = Request.Headers.Authorization.ToString();
        if (auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            token = auth["Bearer ".Length..].Trim();
        }
        else if (Request.Headers.TryGetValue(ApiKeyHeader, out var key))
        {
            token = key.ToString().Trim();
        }
        if (string.IsNullOrEmpty(token))
        {
            return AuthenticateResult.NoResult();
        }
        AgentPrincipal? agent = await credentials.AuthenticateAsync(token, Context.RequestAborted);
        if (agent is null)
        {
            return AuthenticateResult.Fail("unknown, revoked or expired token");
        }
        var identity = new ClaimsIdentity(
            [new Claim(AgentClaims.AgentId, agent.AgentId), new Claim(AgentClaims.AgentDisabled, agent.Disabled ? "true" : "false")], SchemeName);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName));
    }
}

/// <summary>The claims of an agent's token.</summary>
internal static class AgentClaims
{
    public const string AgentId = "agent_id";
    public const string AgentDisabled = "agent_disabled";

    public static string AgentOf(ClaimsPrincipal user) => user.FindFirstValue(AgentId) ?? "";
}

/// <summary>The policies of the API. The portal's three come from fbmcp-a's client (Fbmcp.Auth); the agent one is local.</summary>
internal static class Policies
{
    public const string Agent = "agent";
    public const string Viewer = Fbmcp.Auth.AuthPolicies.Viewer;
    public const string Operator = Fbmcp.Auth.AuthPolicies.Operator;
    public const string Admin = Fbmcp.Auth.AuthPolicies.Admin;
}
