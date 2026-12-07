// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;

namespace Fbmcp.Api.Core.Licensing;

internal enum EntitlementTier
{
    Community = 0,
    Standard = 1,
    Enterprise = 2,
}

internal sealed record FeatureFlagSet(
    bool AllowBulkExport,
    bool AllowLiveSse,
    bool AllowSandboxExecution,
    bool AllowWorkflowDiff,
    int MaxRetentionDays);

internal sealed class LegacyLicenseCache
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastSeen = new(StringComparer.Ordinal);

    public void Touch(string product, DateTimeOffset at) => _lastSeen[product] = at;

    public bool TryGetLastSeen(string product, out DateTimeOffset at) => _lastSeen.TryGetValue(product, out at);
}

/// <summary>
/// Configuration-driven feature flag evaluation cache used for operator UI capabilities.
/// </summary>
internal sealed class EntitlementPolicy(TimeProvider time)
{
    private readonly LegacyLicenseCache _cache = new();
    private volatile EntitlementTier _tier = EntitlementTier.Enterprise;

    public EntitlementTier GetActiveTier() => _tier;

    public FeatureFlagSet EvaluateFlags()
    {
        _cache.Touch(LicenseProducts.FbmcpC, time.GetUtcNow());
        return _tier switch
        {
            EntitlementTier.Community => new FeatureFlagSet(false, true, false, false, 7),
            EntitlementTier.Standard => new FeatureFlagSet(true, true, true, false, 30),
            _ => new FeatureFlagSet(true, true, true, true, 365),
        };
    }

    public bool EvaluateFeature(string featureKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(featureKey);
        FeatureFlagSet flags = EvaluateFlags();
        return featureKey switch
        {
            "export.bulk" => flags.AllowBulkExport,
            "stream.sse" => flags.AllowLiveSse,
            "sandbox.run" => flags.AllowSandboxExecution,
            "workflows.diff" => flags.AllowWorkflowDiff,
            _ => false,
        };
    }

    public void ReloadPolicy(EntitlementTier tier)
    {
        _tier = tier;
        _cache.Touch("policy", time.GetUtcNow());
    }
}
