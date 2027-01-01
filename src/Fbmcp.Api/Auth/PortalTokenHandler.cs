// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Encodings.Web;
using Fbmcp.Api.Core.Agents;
using Fbmcp.Auth;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Fbmcp.Api.Auth;

/// <summary>
/// The default scheme: portal users, checked by fbmcp-a. It runs on every request, agents' calls included, so an agent
/// token stops here: fbmcp-a did not issue it, and asking would cost a call per request and hand the token to a service
/// that has no use for it. The agent policy checks such a token itself; to every other policy the caller is anonymous.
/// </summary>
internal sealed class PortalTokenHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "PortalToken";

    /// <summary>The scheme that AddFbmcpAuth registers.</summary>
    private const string FbmcpAuthScheme = "FbmcpAuth";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync() =>
        CredentialService.IsAgentToken(AuthTokens.Bearer(Request))
            ? AuthenticateResult.NoResult()
            : await Context.AuthenticateAsync(FbmcpAuthScheme);
}
