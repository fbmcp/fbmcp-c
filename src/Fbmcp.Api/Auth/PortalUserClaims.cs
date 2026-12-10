// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using Fbmcp.Api.Core.Portal;
using Fbmcp.Auth;

namespace Fbmcp.Api.Auth;

/// <summary>The signed-in portal user, as fbmcp-a checked them (their Keycloak subject and name).</summary>
internal static class PortalUserClaims
{
    public static PortalUser Of(ClaimsPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);
        AuthUser user = principal.User();
        return new PortalUser(user.UserId, user.UserName);
    }
}
