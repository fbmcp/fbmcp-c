// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using System.Threading.RateLimiting;
using Fbmcp.Api.Auth;
using Fbmcp.Auth;
using Microsoft.AspNetCore.RateLimiting;

namespace Fbmcp.Api.Hosting;

/// <summary>
/// Every signed-in portal user may send at most <c>RateLimit:ApiPerMinute</c> requests a minute to <c>/api/v1</c>
/// (default 600), so one user or one stolen token cannot flood the database. Over that: 429 with Retry-After.
/// The agent and ingest APIs have no limit: an agent's batches must never be dropped (docs/features/auth.md).
/// </summary>
internal static class ApiRateLimit
{
    public const string Policy = "portal-user";

    public static void Add(IServiceCollection services, IConfiguration config)
    {
        int perMinute = Math.Max(1, config.GetValue("RateLimit:ApiPerMinute", 600));
        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.OnRejected = (ctx, _) =>
            {
                ctx.HttpContext.Response.Headers.RetryAfter = "60";
                return ValueTask.CompletedTask;
            };
            o.AddPolicy(Policy, http => RateLimitPartition.GetFixedWindowLimiter(
                http.User.FindFirstValue(AuthClaims.Subject) ?? http.Connection.RemoteIpAddress?.ToString() ?? "anonymous",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = perMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
        });
    }
}
