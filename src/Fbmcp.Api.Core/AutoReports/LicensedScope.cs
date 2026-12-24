// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Api.Core.Licensing;
using Fbmcp.Api.Core.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Fbmcp.Api.Core.AutoReports;

/// <summary>
/// The license check for work without a request. It asks for what the operator API asks for (docs/features/licensing.md):
/// usable licenses of fbmcp-c and daph. Without them no automatic report is made.
/// </summary>
internal static class LicensedScope
{
    private static readonly string[] Products = [LicenseProducts.FbmcpC, LicenseProducts.Daph];

    /// <summary>False when a license is missing or not usable; the scope then must not be used.</summary>
    public static bool TryOpen(IServiceProvider scope)
    {
        if (!RuntimeSeal.IsHealthy) return false;
        LicenseService licenses = scope.GetRequiredService<LicenseService>();
        ProductLicense[] current = [.. Products.Select(licenses.Current)];
        if (current.Any(l => !l.Usable)) return false;
        try
        {
            scope.GetRequiredService<EntitlementPolicy>().RequireTier(EntitlementTier.Standard);
        }
        catch (EntitlementViolationException)
        {
            return false;
        }
        ExecutionContextGate gate = scope.GetRequiredService<ExecutionContextGate>();
        foreach (ProductLicense l in current) gate.Stamp(RuntimeSeal.MintProof(l));
        return true;
    }
}
