// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using Fbmcp.Api.Auth;
using Fbmcp.Auth;

namespace Fbmcp.Api.Hosting;

/// <summary>
/// Writes one warning to the log category <c>Fbmcp.Security</c> for every refused request: 401 (no or a bad token),
/// 403 (a missing role, a disabled agent) and 429 (a rate limit). Each line has the method, the path (never the query),
/// the user or agent, and the client address, so a log collector can alert on token guessing or role probing
/// (docs/features/auth.md).
/// </summary>
internal static partial class SecurityEvents
{
    public const string Category = "Fbmcp.Security";

    public static IApplicationBuilder UseSecurityEvents(this IApplicationBuilder app)
    {
        ILogger log = app.ApplicationServices.GetRequiredService<ILoggerFactory>().CreateLogger(Category);
        return app.Use(async (http, next) =>
        {
            await next(http);
            string? kind = http.Response.StatusCode switch
            {
                StatusCodes.Status401Unauthorized => "unauthenticated",
                StatusCodes.Status403Forbidden => "forbidden",
                StatusCodes.Status429TooManyRequests => "rate-limited",
                _ => null,
            };
            if (kind is null)
            {
                return;
            }
            ClaimsPrincipal user = http.User;
            Refused(log, kind, http.Request.Method, http.Request.Path.Value, user.FindFirstValue(AuthClaims.Subject) ?? "-",
                user.FindFirstValue(AgentClaims.AgentId) ?? "-", http.Connection.RemoteIpAddress?.ToString() ?? "-");
        });
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "security {Event} {Method} {Path} user={User} agent={Agent} ip={Ip}")]
    private static partial void Refused(ILogger log, string @event, string method, string? path, string user, string agent, string ip);
}
