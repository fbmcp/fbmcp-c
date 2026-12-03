// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

// daph's public keys, so fbmcp-c can check the portal's license before it serves /api/v1.
// fbmcp-l exports daph's keys only as TypeScript: copy the values from fbmcp-l/daph/keys/{public,test}/*.pub.json
// by hand when daph's keys change. DaphKeyTests compares the test key with fbmcp-l's daph vectors.

namespace Fbmcp.Api.Core.Licensing;

internal static class DaphProductionLicensePublicKeys
{
    public static IReadOnlyDictionary<string, byte[]> Keys { get; } = new Dictionary<string, byte[]>(StringComparer.Ordinal)
    {
    };
}

#if FBMCP_ENABLE_TEST_LICENSE_KEY
internal static class DaphTestLicensePublicKeys
{
    public static IReadOnlyDictionary<string, byte[]> Keys { get; } = new Dictionary<string, byte[]>(StringComparer.Ordinal)
    {
        ["test-01"] = Convert.FromHexString("f18fe775a502d6672804084df483765448ee1efa9aec73900d918023bbdbccb6"),
    };
}
#endif
