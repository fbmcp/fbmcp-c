// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace Fbmcp.Api.Core.Licensing;

/// <summary>
/// Stateless FBM1 verifier: signature, revocation, product, major version and UTC time windows,
/// in the order of the fbmcp-l README (section 2). Same rules as fbmcp-w's verifier; no shared code.
/// </summary>
internal static class LicenseVerifier
{
    public const long SecondsPerDay = 86_400;
    public const long ClockSkewToleranceSeconds = 86_400;

    /// <summary>fbmcp-c and daph ship together, so both are checked against fbmcp-c's major version.</summary>
    public static int CurrentMajor { get; } = typeof(LicenseVerifier).Assembly.GetName().Version?.Major ?? 0;

    /// <summary>UTC seconds when this assembly was built (Directory.Build.props: FbmcpBuildEpoch); 0 when unknown.</summary>
    public static long BuildEpochUnix { get; } = ReadBuildEpoch();

    /// <summary>Licenses withdrawn before they expired. Empty until one is.</summary>
    public static IReadOnlySet<string> RevokedJtis { get; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>The public keys that sign licenses for <paramref name="product"/>. Test keys only in test-key builds.</summary>
    public static IReadOnlyDictionary<string, byte[]> PublicKeysFor(string product)
    {
        var keys = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        switch (product)
        {
            case LicenseProducts.FbmcpC:
                Add(keys, ProductionLicensePublicKeys.Keys);
#if FBMCP_ENABLE_TEST_LICENSE_KEY
                Add(keys, TestLicensePublicKeys.Keys);
#endif
                break;
            case LicenseProducts.Daph:
                Add(keys, DaphProductionLicensePublicKeys.Keys);
#if FBMCP_ENABLE_TEST_LICENSE_KEY
                Add(keys, DaphTestLicensePublicKeys.Keys);
#endif
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(product), product, "Unknown product.");
        }
        return keys;
    }

    private static void Add(Dictionary<string, byte[]> keys, IReadOnlyDictionary<string, byte[]> from)
    {
        foreach ((string kid, byte[] key) in from)
        {
            keys.TryAdd(kid, key);
        }
    }

    public static LicenseVerificationResult Verify(
        string? token,
        string expectedProduct,
        int currentMajor,
        IReadOnlyDictionary<string, byte[]> publicKeys,
        long nowUnix,
        long buildEpochUnix = 0,
        IReadOnlySet<string>? revokedJtis = null,
        long? highWaterUnix = null)
    {
        ArgumentNullException.ThrowIfNull(expectedProduct);
        ArgumentNullException.ThrowIfNull(publicKeys);

        if (string.IsNullOrWhiteSpace(token))
        {
            return new(LicenseState.Missing, false, null, "No license token was found.");
        }

        string[] parts = token.Trim().Split('.');
        if (parts.Length != 3 || parts[0] != "FBM1")
        {
            return new(LicenseState.InvalidFormat, false, null, "License token must be formatted as FBM1.<payload>.<signature>.");
        }

        if (!Base64Url.TryDecode(parts[1], out byte[] payloadBytes)
            || !Base64Url.TryDecode(parts[2], out byte[] signature)
            || signature.Length != 64)
        {
            return new(LicenseState.InvalidFormat, false, null, "License token has invalid base64url encoding or signature length.");
        }

        LicensePayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<LicensePayload>(payloadBytes);
        }
        catch (JsonException)
        {
            return new(LicenseState.InvalidFormat, false, null, "License payload is not valid JSON.");
        }

        if (payload is null
            || payload.V != 1
            || string.IsNullOrWhiteSpace(payload.Kid)
            || string.IsNullOrWhiteSpace(payload.Jti)
            || string.IsNullOrWhiteSpace(payload.Product)
            || string.IsNullOrWhiteSpace(payload.Customer)
            || payload.Iat <= 0
            || payload.Nbf < 0
            || payload.Exp < 0
            || payload.WarnDays < 0
            || payload.GraceDays < 0
            || payload.MaxMajor < 0)
        {
            return new(LicenseState.InvalidFormat, false, null, "License payload has missing or out-of-range fields.");
        }

        if (!publicKeys.TryGetValue(payload.Kid, out byte[]? publicKey) || publicKey.Length != 32)
        {
            return new(LicenseState.UnknownKey, false, payload, $"Unknown signing key id '{payload.Kid}'.");
        }

        if (!Ed25519Verifier.Verify(Encoding.ASCII.GetBytes("FBM1." + parts[1]), signature, publicKey))
        {
            return new(LicenseState.InvalidSignature, false, payload, "Ed25519 signature verification failed.");
        }

        if (revokedJtis is not null && revokedJtis.Contains(payload.Jti))
        {
            return new(LicenseState.Revoked, false, payload, $"License '{payload.Jti}' has been revoked.");
        }

        if (payload.Product != expectedProduct)
        {
            return new(LicenseState.WrongProduct, false, payload, $"License is for product '{payload.Product}', expected '{expectedProduct}'.");
        }

        if (currentMajor > payload.MaxMajor)
        {
            return new(LicenseState.UnsupportedVersion, false, payload,
                $"Major version {currentMajor} exceeds licensed max_major {payload.MaxMajor}.");
        }

        if ((buildEpochUnix > 0 && nowUnix < buildEpochUnix - ClockSkewToleranceSeconds)
            || nowUnix < payload.Iat - ClockSkewToleranceSeconds
            || (highWaterUnix is { } hw && nowUnix < hw - ClockSkewToleranceSeconds))
        {
            return new(LicenseState.ClockSkew, false, payload,
                "System clock appears to be set earlier than the build, the license issue time, or the last time seen by the server.");
        }

        if (nowUnix < payload.Nbf)
        {
            return new(LicenseState.NotYetValid, false, payload, $"License is not valid before {Iso(payload.Nbf)}.");
        }

        if (payload.Exp == 0)
        {
            return new(LicenseState.Valid, true, payload, "Perpetual license is valid.");
        }

        long graceEnd = payload.Exp + (payload.GraceDays * SecondsPerDay);
        long warnStart = payload.Exp - (payload.WarnDays * SecondsPerDay);

        if (nowUnix >= graceEnd)
        {
            return new(LicenseState.Expired, false, payload,
                $"License expired on {Iso(payload.Exp)} and the {payload.GraceDays}-day grace period has ended.", 0, 0);
        }

        if (nowUnix >= payload.Exp)
        {
            long graceLeft = (graceEnd - nowUnix + SecondsPerDay - 1) / SecondsPerDay;
            return new(LicenseState.GracePeriod, true, payload,
                $"License expired on {Iso(payload.Exp)}; running in grace period ({graceLeft} day(s) left).", 0, graceLeft);
        }

        long daysLeft = (payload.Exp - nowUnix + SecondsPerDay - 1) / SecondsPerDay;
        return nowUnix >= warnStart
            ? new(LicenseState.ExpiringSoon, true, payload, $"License expires in {daysLeft} day(s) ({Iso(payload.Exp)}).", daysLeft)
            : new(LicenseState.Valid, true, payload, $"License is valid ({daysLeft} day(s) remaining).", daysLeft);
    }

    private static string Iso(long unix) => DateTimeOffset.FromUnixTimeSeconds(unix).ToString("O", CultureInfo.InvariantCulture);

    private static long ReadBuildEpoch()
    {
        foreach (AssemblyMetadataAttribute attr in typeof(LicenseVerifier).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
        {
            if (attr.Key == "FbmcpBuildEpoch" && long.TryParse(attr.Value, CultureInfo.InvariantCulture, out long epoch))
            {
                return epoch;
            }
        }
        return 0;
    }
}
