// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fbmcp.Api.Agents;
using Fbmcp.Api.Auth;
using Fbmcp.Api.Core.Agents;
using Fbmcp.Api.Core.Licensing;
using Fbmcp.Api.Core.Portal;
using Fbmcp.Api.Core;
using Fbmcp.Api.Data;
using Fbmcp.Api.Hosting;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Fbmcp.Api.Licensing;

/// <summary>A product's checked license. Times are UTC; ExpiresAt is null for a perpetual license.</summary>
internal sealed record ProductLicenseDto(
    string Product, string State, bool Usable, bool InGrace, bool ExpiringSoon, DateTimeOffset? ExpiresAt,
    string? Customer, string? LicenseId, string Reason, string Source, long? DaysRemaining, long? GraceDaysRemaining)
{
    public static ProductLicenseDto From(ProductLicense l) => new(
        l.Product, l.Result.State.ToString(), l.Usable, l.Result.State == LicenseState.GracePeriod, l.Result.State == LicenseState.ExpiringSoon,
        l.ExpiresAt, l.Result.Payload?.Customer, l.Result.Payload?.Jti, l.Result.Reason, l.Source, l.Result.DaysRemaining, l.Result.GraceDaysRemaining);
}

/// <summary>An agent's fbmcp-w, fbme, fbmp and fbmdr licenses, as it sent them when it last registered.</summary>
internal sealed record AgentLicenseRowDto(string AgentId, string? DisplayName, bool Online, bool Disabled, DateTimeOffset? RegisteredAt, AgentLicenses? Licenses);

internal sealed record LicensesDto(ProductLicenseDto FbmcpC, ProductLicenseDto Daph, IReadOnlyList<AgentLicenseRowDto> Agents);

/// <summary>daph's token, for the portal to check itself in the browser. Null when there is none.</summary>
internal sealed record DaphTokenDto(string? Token);

internal sealed record PutLicenseRequest(string? Token);

/// <summary>License status and upload (docs/features/licensing.md). All work without licenses, so the portal can show why.</summary>
internal static class LicenseEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        RouteGroupBuilder g = api.MapGroup("/licenses").WithTags("Licenses").WithMetadata(new AllowUnlicensed());
        g.MapGet("", List).WithName("listLicenses").RequireAuthorization(Policies.Viewer);
        g.MapGet("/daph/token", DaphToken).WithName("getDaphLicenseToken").RequireAuthorization(Policies.Viewer);
        g.MapPut("/{product}", Put).WithName("putLicense").RequireAuthorization(Policies.Admin);
    }

    private static async Task<Ok<LicensesDto>> List(
        ClaimsPrincipal p, IOptions<AccessOptions> access, LicenseService licenses, FbmcpDbContext db, AgentRegistry registry, CancellationToken ct)
    {
        List<Agent> agents = access.Value.HidesStaff(p) ? [] : await db.Agents.AsNoTracking().OrderBy(a => a.Id).ToListAsync(ct);
        return TypedResults.Ok(new LicensesDto(
            ProductLicenseDto.From(licenses.Current(LicenseProducts.FbmcpC)),
            ProductLicenseDto.From(licenses.Current(LicenseProducts.Daph)),
            agents.Select(a => new AgentLicenseRowDto(a.Id, a.DisplayName, registry.IsOnline(a), a.Disabled, a.RegisteredAt, ParseLicenses(a.Licenses))).ToList()));
    }

    private static AgentLicenses? ParseLicenses(string? json)
    {
        if (json is null)
        {
            return null;
        }
        try
        {
            return JsonSerializer.Deserialize<AgentLicenses>(json, JsonSerializerOptions.Web);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static Ok<DaphTokenDto> DaphToken(LicenseService licenses) =>
        TypedResults.Ok(new DaphTokenDto(licenses.Current(LicenseProducts.Daph).Token));

    /// <summary>
    /// Stores an admin's license. A token that can never become usable (bad format or signature, another product,
    /// revoked, expired, too old a major version) is refused with 400; one that is only not valid yet is kept.
    /// </summary>
    private static async Task<Results<Ok<ProductLicenseDto>, ValidationProblem, NotFound>> Put(
        string product, [FromBody] PutLicenseRequest body, ClaimsPrincipal p, LicenseService licenses, FbmcpDbContext db,
        PortalActionLog log, TimeProvider time, CancellationToken ct)
    {
        if (!LicenseProducts.IsKnown(product))
        {
            return TypedResults.NotFound();
        }
        string token = body.Token?.Trim() ?? "";
        LicenseVerificationResult r = await licenses.CheckAsync(product, token, ct);
        if (!r.IsUsable && r.State is not (LicenseState.NotYetValid or LicenseState.ClockSkew) || r.Payload is not { } payload)
        {
            return TypedResults.ValidationProblem(
                new Dictionary<string, string[]> { ["token"] = [r.Reason] },
                title: $"The license was refused: {r.State}.",
                extensions: new Dictionary<string, object?> { ["state"] = r.State.ToString() });
        }

        PortalUser user = PortalUserClaims.Of(p);
        StoredLicense? row = await db.Licenses.FirstOrDefaultAsync(l => l.Product == product, ct);
        if (row is null)
        {
            row = new StoredLicense { Product = product };
            db.Licenses.Add(row);
        }
        row.Token = token;
        row.Jti = payload.Jti;
        row.Customer = payload.Customer;
        row.ExpiresAt = payload.Exp > 0 ? DateTimeOffset.FromUnixTimeSeconds(payload.Exp) : null;
        row.UpdatedAt = time.GetUtcNow();
        row.UpdatedBy = user.Name;
        await db.SaveChangesAsync(ct);

        // Never the token itself.
        await log.RecordAsync(user, "license.updated", "license", product, new JsonObject
        {
            ["licenseId"] = payload.Jti,
            ["customer"] = payload.Customer,
            ["expiresAt"] = row.ExpiresAt,
            ["state"] = r.State.ToString(),
        }, ct);

        await licenses.RefreshAsync(ct);
        return TypedResults.Ok(ProductLicenseDto.From(licenses.Current(product)));
    }
}
