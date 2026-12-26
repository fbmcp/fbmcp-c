// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.Core.Hygiene;

internal sealed record CustomRedactionRule(string Id, string Name, string Pattern, string? Replacement, bool Enabled);

internal sealed record HygieneConfig(
    bool Enabled,
    string Mode,
    IReadOnlyDictionary<string, bool> Detectors,
    IReadOnlyList<CustomRedactionRule> CustomRules,
    int Version)
{
    public string ETag => $"\"h{Version}\"";
}

internal sealed record RedactionMatchSummary(string Rule, int Count);

internal sealed record RedactionTestOutcome(string Redacted, int MatchCount, IReadOnlyList<RedactionMatchSummary> Matches);

/// <summary>Built-in PII/secret detectors (with Luhn check for card PANs) and custom regex scrubbing.</summary>
internal static partial class RedactionEngine
{
    public static readonly IReadOnlyList<string> BuiltInDetectors =
        ["credit_card", "jwt", "api_key", "ssn", "email", "ipv4", "phone"];

    public static readonly IReadOnlyDictionary<string, bool> DefaultDetectors = new Dictionary<string, bool>(StringComparer.Ordinal)
    {
        ["credit_card"] = true,
        ["jwt"] = true,
        ["api_key"] = true,
        ["ssn"] = true,
        ["email"] = false,
        ["ipv4"] = false,
        ["phone"] = false,
    };

    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(100);

    public static RedactionTestOutcome Scrub(string input, HygieneConfig config)
    {
        if (string.IsNullOrEmpty(input))
            return new(input, 0, []);

        string text = input;
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        bool hashMode = string.Equals(config.Mode, "hash", StringComparison.OrdinalIgnoreCase);

        void Apply(string ruleName, Regex rx, Func<string, bool>? predicate, string? customRepl)
        {
            int hits = 0;
            try
            {
                text = rx.Replace(text, m =>
                {
                    if (predicate is not null && !predicate(m.Value)) return m.Value;
                    hits++;
                    if (!string.IsNullOrWhiteSpace(customRepl)) return customRepl;
                    return hashMode ? HashToken(m.Value) : $"[REDACTED:{ruleName}]";
                });
            }
            catch (RegexMatchTimeoutException) { }
            if (hits > 0) counts[ruleName] = counts.GetValueOrDefault(ruleName) + hits;
        }

        if (config.Detectors.GetValueOrDefault("credit_card"))
            Apply("credit_card", CreditCardRx(), IsValidLuhn, null);
        if (config.Detectors.GetValueOrDefault("jwt"))
            Apply("jwt", JwtRx(), null, null);
        if (config.Detectors.GetValueOrDefault("api_key"))
            Apply("api_key", ApiKeyRx(), null, null);
        if (config.Detectors.GetValueOrDefault("ssn"))
            Apply("ssn", SsnRx(), null, null);
        if (config.Detectors.GetValueOrDefault("email"))
            Apply("email", EmailRx(), null, null);
        if (config.Detectors.GetValueOrDefault("ipv4"))
            Apply("ipv4", Ipv4Rx(), null, null);
        if (config.Detectors.GetValueOrDefault("phone"))
            Apply("phone", PhoneRx(), null, null);

        foreach (CustomRedactionRule r in config.CustomRules)
        {
            if (!r.Enabled || string.IsNullOrWhiteSpace(r.Pattern)) continue;
            try
            {
                var rx = new Regex(r.Pattern, RegexOptions.CultureInvariant, RegexTimeout);
                Apply(string.IsNullOrWhiteSpace(r.Name) ? r.Id : r.Name, rx, null, r.Replacement);
            }
            catch (ArgumentException) { }
        }

        List<RedactionMatchSummary> matches = [.. counts.OrderByDescending(x => x.Value).Select(x => new RedactionMatchSummary(x.Key, x.Value))];
        return new(text, matches.Sum(m => m.Count), matches);
    }

    internal static bool IsValidLuhn(string raw)
    {
        int sum = 0, digits = 0;
        bool dbl = false;
        for (int i = raw.Length - 1; i >= 0; i--)
        {
            char c = raw[i];
            if (c < '0' || c > '9') continue;
            int d = c - '0';
            if (dbl)
            {
                d *= 2;
                if (d > 9) d -= 9;
            }
            sum += d;
            digits++;
            dbl = !dbl;
        }
        return digits is >= 13 and <= 19 && sum % 10 == 0;
    }

    private static string HashToken(string value)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return $"[HASH:{Convert.ToHexStringLower(hash.AsSpan(0, 4))}]";
    }

    [GeneratedRegex(@"\b(?:\d[ -]*?){13,19}\b", RegexOptions.CultureInvariant, 100)]
    private static partial Regex CreditCardRx();

    [GeneratedRegex(@"\beyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\b", RegexOptions.CultureInvariant, 100)]
    private static partial Regex JwtRx();

    [GeneratedRegex(@"\b(?:AKIA[0-9A-Z]{16}|sk_(?:live|test)_[0-9A-Za-z]{16,}|ghp_[0-9A-Za-z]{36}|AIza[0-9A-Za-z_-]{35})\b", RegexOptions.CultureInvariant, 100)]
    private static partial Regex ApiKeyRx();

    [GeneratedRegex(@"\b\d{3}-\d{2}-\d{4}\b", RegexOptions.CultureInvariant, 100)]
    private static partial Regex SsnRx();

    [GeneratedRegex(@"\b[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}\b", RegexOptions.CultureInvariant, 100)]
    private static partial Regex EmailRx();

    [GeneratedRegex(@"\b(?:(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)\.){3}(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)\b", RegexOptions.CultureInvariant, 100)]
    private static partial Regex Ipv4Rx();

    [GeneratedRegex(@"\+\d{1,3}[ -]?\(?\d{2,4}\)?[ -]?\d{3,4}[ -]?\d{3,4}\b", RegexOptions.CultureInvariant, 100)]
    private static partial Regex PhoneRx();
}

/// <summary>Manages persisted PII scrubbing settings and per-workflow retention overrides.</summary>
internal sealed class HygieneService(FbmcpDbContext db, TimeProvider time)
{
    public async Task<HygieneConfig> GetAsync(CancellationToken ct)
    {
        HygieneSettingsRow? row = await db.HygieneSettings.AsNoTracking().FirstOrDefaultAsync(ct);
        if (row is null)
            return new(false, "mask", RedactionEngine.DefaultDetectors, [], 0);
        return FromRow(row);
    }

    public async Task<HygieneConfig?> SaveAsync(
        string? ifMatch, bool enabled, string mode, IReadOnlyDictionary<string, bool> detectors,
        IReadOnlyList<CustomRedactionRule> customRules, string by, CancellationToken ct)
    {
        HygieneSettingsRow? row = await db.HygieneSettings.FirstOrDefaultAsync(ct);
        string currentTag = $"\"h{row?.Version ?? 0}\"";
        if (!string.IsNullOrWhiteSpace(ifMatch) && ifMatch.Trim() != currentTag) return null;

        if (row is null)
        {
            row = new HygieneSettingsRow();
            db.HygieneSettings.Add(row);
        }
        row.Enabled = enabled;
        row.Mode = string.Equals(mode, "hash", StringComparison.OrdinalIgnoreCase) ? "hash" : "mask";
        var normalized = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (string key in RedactionEngine.BuiltInDetectors)
            normalized[key] = detectors.GetValueOrDefault(key, false);
        row.Detectors = JsonSerializer.Serialize(normalized);
        row.CustomRules = JsonSerializer.Serialize(customRules);
        row.Version++;
        row.UpdatedBy = by;
        row.UpdatedAt = time.GetUtcNow();
        await db.SaveChangesAsync(ct);
        return FromRow(row);
    }

    public async Task<IReadOnlyList<WorkflowRetentionPolicy>> ListRetentionAsync(CancellationToken ct) =>
        await db.WorkflowRetentionPolicies.AsNoTracking().OrderBy(r => r.WorkflowId).ToListAsync(ct);

    public async Task<WorkflowRetentionPolicy> SaveRetentionAsync(
        string workflowId, int hotRowsDays, int warmSummariesDays, int runResultsDays, string by, CancellationToken ct)
    {
        WorkflowRetentionPolicy? row = await db.WorkflowRetentionPolicies.FirstOrDefaultAsync(r => r.WorkflowId == workflowId, ct);
        if (row is null)
        {
            row = new WorkflowRetentionPolicy { WorkflowId = workflowId };
            db.WorkflowRetentionPolicies.Add(row);
        }
        row.HotRowsDays = Math.Clamp(hotRowsDays, 0, 3650);
        row.WarmSummariesDays = Math.Clamp(warmSummariesDays, 0, 3650);
        row.RunResultsDays = Math.Clamp(runResultsDays, 0, 3650);
        row.UpdatedBy = by;
        row.UpdatedAt = time.GetUtcNow();
        await db.SaveChangesAsync(ct);
        return row;
    }

    public async Task<bool> DeleteRetentionAsync(string workflowId, CancellationToken ct)
    {
        WorkflowRetentionPolicy? row = await db.WorkflowRetentionPolicies.FirstOrDefaultAsync(r => r.WorkflowId == workflowId, ct);
        if (row is null) return false;
        db.WorkflowRetentionPolicies.Remove(row);
        await db.SaveChangesAsync(ct);
        return true;
    }

    private static HygieneConfig FromRow(HygieneSettingsRow row)
    {
        Dictionary<string, bool> det;
        try { det = JsonSerializer.Deserialize<Dictionary<string, bool>>(row.Detectors) ?? new(RedactionEngine.DefaultDetectors); }
        catch (JsonException) { det = new(RedactionEngine.DefaultDetectors); }
        List<CustomRedactionRule> rules;
        try { rules = JsonSerializer.Deserialize<List<CustomRedactionRule>>(row.CustomRules) ?? []; }
        catch (JsonException) { rules = []; }
        return new(row.Enabled, row.Mode, det, rules, row.Version);
    }
}
