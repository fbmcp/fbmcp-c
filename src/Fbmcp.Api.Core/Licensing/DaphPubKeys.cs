// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

// daph's public keys, so fbmcp-c can check the portal's license before it serves /api/v1.
// fbmcp-l exports daph's keys only as TypeScript: copy the values from fbmcp-l/daph/keys/public/*.pub.json
// by hand when daph's keys change.

namespace Fbmcp.Api.Core.Licensing;

internal static class DaphProductionLicensePublicKeys
{
    public static IReadOnlyDictionary<string, byte[]> Keys { get; } = new Dictionary<string, byte[]>(StringComparer.Ordinal)
    {
        ["2026-01"] = Convert.FromHexString("d2414f747fc3416dba38f5883fee010034bf2d681273d5fd85fcaa83d800f024"),
    };
}
