// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Fbmcp.Api.Core.Configs;

/// <summary>
/// The domain (dashboard preset) of a workflow (docs/features/datasets.md). The config names it in
/// <c>dataset.dashboard.preset</c>; when it does not, the dataset's fields decide, with the same rules as daph's
/// <c>inferPreset</c>, so daph, fbmcp-query and fbmcp-assist put every workflow in the same domain.
/// </summary>
internal static partial class Presets
{
    public const string Monitoring = "monitoring";
    public const string Schools = "schools";
    public const string Hotels = "hotels";
    public const string Financial = "financial";
    public const string RealEstate = "real-estate";

    /// <summary>Every domain, in daph's order.</summary>
    public static readonly IReadOnlyList<string> All = [Monitoring, Schools, Hotels, Financial, RealEstate];

    public static bool IsKnown(string? preset) => preset is not null && All.Contains(preset, StringComparer.Ordinal);

    /// <summary>The workflow's domain: the one its dataset names, else the one its fields suggest; monitoring for plain events.</summary>
    public static string Of(JsonObject? dataset, string workflowId)
    {
        if (dataset?["dashboard"] is JsonObject dash && dash["preset"] is JsonValue p && p.TryGetValue(out string? named) && IsKnown(named))
        {
            return named!;
        }
        if (dataset is null)
        {
            return Monitoring;
        }
        HashSet<string> fields = dataset["fields"] is JsonObject f
            ? f.Select(kv => kv.Key.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal)
            : [];
        if (fields.Contains("open") && fields.Contains("high") && fields.Contains("low") && fields.Contains("close"))
        {
            return Financial;
        }
        if ((fields.Contains("price") && (fields.Contains("postcode") || fields.Contains("property_type_name") || fields.Contains("tenure_name")))
            || RealEstateId().IsMatch(workflowId))
        {
            return RealEstate;
        }
        if (fields.Contains("gop") || fields.Contains("revpar") || fields.Contains("net_operating_income")
            || fields.Contains("total_revenue") || fields.Contains("booking_id") || HotelId().IsMatch(workflowId))
        {
            return Hotels;
        }
        string? shape = dataset["shape"] is JsonValue s && s.TryGetValue(out string? sv) ? sv : null;
        if (dataset["subject"] is not null || shape is "records" or "measurements")
        {
            return Schools;
        }
        return Monitoring;
    }

    [GeneratedRegex("real[-_]?estate|ppd|property[-_]?sales", RegexOptions.IgnoreCase)]
    private static partial Regex RealEstateId();

    [GeneratedRegex("hotel|pnl|usali", RegexOptions.IgnoreCase)]
    private static partial Regex HotelId();
}
