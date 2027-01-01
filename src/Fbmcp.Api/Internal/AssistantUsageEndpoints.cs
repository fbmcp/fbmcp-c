// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Api.Core.Assistant;
using Fbmcp.Api.Core.Licensing;
using Fbmcp.Api.Licensing;
using Fbmcp.Auth.Database;
using Microsoft.AspNetCore.Mvc;

namespace Fbmcp.Api.Internal;

/// <summary>
/// <c>/internal/v1/assistant-usage</c>: where fbmcp-assist sets tokens aside and counts them. The caller is the service, not the user, who
/// could otherwise lower their own count: its certificate says so.
/// </summary>
internal static class AssistantUsageEndpoints
{
    public const string Path = "/internal/v1/assistant-usage";

    /// <summary>More than one answer can cost.</summary>
    private const long MaxReservation = 10_000_000;

    public static void Map(WebApplication app)
    {
        RouteGroupBuilder g = app.MapGroup(Path).AllowAnonymous().WorksAcrossUsers().ExcludeFromDescription()
            .WithMetadata(new RequiresLicense(StatusCodes.Status403Forbidden, LicenseProducts.FbmcpC));
        g.MapGet("", async (int? days, AssistantUsageService usage, CancellationToken ct) => TypedResults.Ok(await usage.RecentAsync(days ?? 30, ct)));
        g.MapPost("/reservations", async Task<IResult> ([FromBody] AssistantReservationInput body, AssistantUsageService usage, CancellationToken ct) =>
            body.UserId is not { Length: > 0 and <= 128 } || string.IsNullOrEmpty(body.Model) || body.Tokens is < 1 or > MaxReservation || body.DailyTokens < 0
                ? TypedResults.ValidationProblem(new Dictionary<string, string[]>
                {
                    [""] = [$"a userId of 1-128 characters, a model, 1-{MaxReservation} tokens and dailyTokens of 0 or more"],
                })
                : TypedResults.Ok(await usage.ReserveAsync(body, ct)));
        g.MapPost("/reservations/{id:guid}/settle", async Task<IResult> (Guid id, [FromBody] AssistantSettlement body, AssistantUsageService usage, CancellationToken ct) =>
            await usage.SettleAsync(id, body, ct) ? TypedResults.NoContent() : TypedResults.NotFound());
    }
}
