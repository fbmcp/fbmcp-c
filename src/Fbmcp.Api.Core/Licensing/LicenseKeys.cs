// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Api.Core.Runtime;

namespace Fbmcp.Api.Core.Licensing;

/// <summary>
/// The public keys that sign each product's licenses. The server uses <see cref="Production"/>, fbmcp-l's real keys.
/// Only tests build other key sets, from the test key in fbmcp-l's golden vectors.
/// </summary>
internal sealed class LicenseKeys(IReadOnlyDictionary<string, IReadOnlyDictionary<string, byte[]>> byProduct)
{
    public static LicenseKeys Production { get; } = new(new Dictionary<string, IReadOnlyDictionary<string, byte[]>>(StringComparer.Ordinal)
    {
        [LicenseProducts.FbmcpC] = MaskedKeyVault.GetLicenseKeys(LicenseProducts.FbmcpC),
        [LicenseProducts.Daph] = MaskedKeyVault.GetLicenseKeys(LicenseProducts.Daph),
    });

    /// <summary>The keys for <paramref name="product"/>.</summary>
    public IReadOnlyDictionary<string, byte[]> For(string product) =>
        byProduct.TryGetValue(product, out IReadOnlyDictionary<string, byte[]>? keys)
            ? keys
            : throw new ArgumentOutOfRangeException(nameof(product), product, "Unknown product.");
}
