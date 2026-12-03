// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Serialization;

namespace Fbmcp.Api.Core.Licensing;

/// <summary>The two products fbmcp-c checks: itself and the portal (daph).</summary>
internal static class LicenseProducts
{
    public const string FbmcpC = "fbmcp-c";
    public const string Daph = "daph";

    public static readonly IReadOnlyList<string> All = [FbmcpC, Daph];

    public static bool IsKnown(string? product) => product is FbmcpC or Daph;
}

/// <summary>Result of checking a license, in fbmcp-l's validation order (fbmcp-l README, section 2).</summary>
internal enum LicenseState
{
    Valid = 0,
    ExpiringSoon = 1,
    GracePeriod = 2,
    Missing = 3,
    InvalidFormat = 4,
    UnknownKey = 5,
    InvalidSignature = 6,
    WrongProduct = 7,
    UnsupportedVersion = 8,
    Revoked = 9,
    ClockSkew = 10,
    NotYetValid = 11,
    Expired = 12,
}

/// <summary>The signed FBM1 payload.</summary>
internal sealed record LicensePayload
{
    [JsonPropertyName("v")]
    public int V { get; init; } = 1;

    [JsonPropertyName("kid")]
    public string Kid { get; init; } = "";

    [JsonPropertyName("jti")]
    public string Jti { get; init; } = "";

    [JsonPropertyName("product")]
    public string Product { get; init; } = "";

    [JsonPropertyName("customer")]
    public string Customer { get; init; } = "";

    [JsonPropertyName("iat")]
    public long Iat { get; init; }

    [JsonPropertyName("nbf")]
    public long Nbf { get; init; }

    [JsonPropertyName("exp")]
    public long Exp { get; init; }

    [JsonPropertyName("warn_days")]
    public int WarnDays { get; init; } = 30;

    [JsonPropertyName("grace_days")]
    public int GraceDays { get; init; } = 14;

    [JsonPropertyName("max_major")]
    public int MaxMajor { get; init; }
}

/// <summary>
/// The outcome of one check. Usable is true for Valid, ExpiringSoon and GracePeriod: the product runs,
/// with a warning in the last two.
/// </summary>
internal sealed record LicenseVerificationResult(
    LicenseState State,
    bool IsUsable,
    LicensePayload? Payload,
    string Reason,
    long? DaysRemaining = null,
    long? GraceDaysRemaining = null);
