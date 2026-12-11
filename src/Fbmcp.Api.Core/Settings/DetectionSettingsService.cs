// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.Core.Settings;

/// <summary>One detection setting: its default and the range fbmcp-c accepts.</summary>
internal sealed record DetectionSetting(double Default, double Min, double Max, bool Whole = false);

/// <summary>The stored overrides, the defaults beside them, and the version the ETag is made from.</summary>
internal sealed record DetectionSettingsDocument(IReadOnlyDictionary<string, double> Values, int Version)
{
    public string ETag => $"\"d{Version}\"";
}

/// <summary>
/// The portal-wide detection settings (docs/features/detection-settings.md): what the Overview, the reports and the
/// dashboards call unusual, the length of the usual-day window, and how long silence means a stopped run. One set for
/// everyone, so a report and the Overview agree. A workflow's own thresholds still win over these for that workflow.
/// </summary>
internal sealed class DetectionSettingsService(FbmcpDbContext db, TimeProvider time)
{
    public const string BaselineDays = "baselineDays";
    public const string RunSilenceMinutes = "runSilenceMinutes";

    /// <summary>Every setting by name. Times are in minutes, shares from 0 to 1.</summary>
    public static readonly IReadOnlyDictionary<string, DetectionSetting> All = new Dictionary<string, DetectionSetting>(StringComparer.Ordinal)
    {
        ["eventsRatio"] = new(2, 1, 1000),
        ["eventsMinExtra"] = new(100, 0, 1e9),
        ["terminalRatio"] = new(4, 1, 1000),
        ["terminalMinExtra"] = new(200, 0, 1e9),
        ["terminalShare"] = new(0.5, 0, 1),
        ["failRatio"] = new(2, 1, 1000),
        ["failMin"] = new(20, 0, 1e9),
        ["slowRatio"] = new(1.5, 1, 1000),
        ["slowMin"] = new(20, 0, 1e9),
        [BaselineDays] = new(14, 1, 90, true),
        ["agentStaleMinutes"] = new(15, 1, 1440, true),
        [RunSilenceMinutes] = new(10, 1, 1440, true),
        ["overviewMaxItems"] = new(8, 1, 50, true),
        ["quietMinUsual"] = new(200, 0, 1e9),
        ["quietShare"] = new(0.1, 0, 1),
        ["subsystemLimit"] = new(25, 1, 200, true),
        ["facetLimit"] = new(30, 1, 200, true),
        ["ruleBuckets"] = new(120, 10, 500, true),
        ["heatMinExtraFloor"] = new(5, 0, 1e6),
        ["liveSlackMinutes"] = new(60, 1, 10080, true),
    };

    public static IReadOnlyDictionary<string, double> Defaults { get; } =
        All.ToDictionary(x => x.Key, x => x.Value.Default, StringComparer.Ordinal);

    /// <summary>Adds an error per entry that is not a setting or out of its range. Returns the valid values.</summary>
    public static Dictionary<string, double> Check(JsonObject? values, Dictionary<string, string[]> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        var result = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach ((string key, JsonNode? value) in values ?? [])
        {
            if (!All.TryGetValue(key, out DetectionSetting? s)) errors[key] = ["not a detection setting"];
            else if (value is not JsonValue v || !v.TryGetValue(out double n) || !double.IsFinite(n) || n < s.Min || n > s.Max || (s.Whole && n != Math.Floor(n)))
            {
                errors[key] = [$"{(s.Whole ? "a whole number" : "a number")} from {s.Min:0.###} to {s.Max:0.###}"];
            }
            else result[key] = n;
        }
        return result;
    }

    /// <summary>The stored overrides.</summary>
    public async Task<DetectionSettingsDocument> GetAsync(CancellationToken ct)
    {
        DetectionSettingsRow? row = await db.DetectionSettings.AsNoTracking().FirstOrDefaultAsync(ct);
        return row is null ? new DetectionSettingsDocument(new Dictionary<string, double>(), 0) : From(row);
    }

    /// <summary>Every setting: the defaults with the stored overrides on top.</summary>
    public async Task<IReadOnlyDictionary<string, double>> EffectiveAsync(CancellationToken ct)
    {
        var all = new Dictionary<string, double>(Defaults, StringComparer.Ordinal);
        foreach ((string key, double value) in (await GetAsync(ct)).Values) all[key] = value;
        return all;
    }

    /// <summary>Replaces the overrides. With <paramref name="ifMatch"/>, only when it is still the current ETag; otherwise null (stale).</summary>
    public async Task<DetectionSettingsDocument?> SaveAsync(string? ifMatch, IReadOnlyDictionary<string, double> values, string by, CancellationToken ct)
    {
        DetectionSettingsRow? row = await db.DetectionSettings.FirstOrDefaultAsync(ct);
        string current = new DetectionSettingsDocument(values, row?.Version ?? 0).ETag;
        if (!string.IsNullOrWhiteSpace(ifMatch) && ifMatch.Trim() != current) return null;
        if (row is null)
        {
            row = new DetectionSettingsRow();
            db.DetectionSettings.Add(row);
        }
        // Values equal to the default are not stored: the defaults stay the single source for them.
        var overrides = new JsonObject();
        foreach ((string key, double v) in values.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            if (v != All[key].Default) overrides[key] = v;
        }
        row.Values = overrides.ToJsonString();
        row.Version++;
        row.UpdatedBy = by;
        row.UpdatedAt = time.GetUtcNow();
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            return null;
        }
        return From(row);
    }

    private static DetectionSettingsDocument From(DetectionSettingsRow row)
    {
        var values = new Dictionary<string, double>(StringComparer.Ordinal);
        if (JsonNode.Parse(row.Values) is JsonObject o)
        {
            foreach ((string key, JsonNode? n) in o)
            {
                if (All.ContainsKey(key) && n is JsonValue v && v.TryGetValue(out double d)) values[key] = d;
            }
        }
        return new DetectionSettingsDocument(values, row.Version);
    }
}
