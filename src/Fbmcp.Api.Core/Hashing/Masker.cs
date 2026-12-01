// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.RegularExpressions;

namespace Fbmcp.Api.Core.Hashing;

/// <summary>
/// Masks the parts of a log line that change between occurrences of one log statement (docs/plan.md
/// 1.3, row_simhash version 1, step 1). The rules run in this order, each on the result of the last,
/// then the text is lowercased. fbmcp-w implements the same rules; the test vectors check both.
/// </summary>
internal static partial class Masker
{
    public static string Mask(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0)
        {
            return "";
        }
        string s = text.Length >= 19 && text.AsSpan().Contains('-') && text.AsSpan().Contains(':')
            ? DateTime().Replace(text, "<ts>")
            : text;
        return MaskAfterDateTime(s);
    }

    /// <summary>Masks text with a per-worker cache keyed after ISO-8601 DateTime stripping so repeating log lines skip 7 regexes.</summary>
    public static string MaskCached(string text, Dictionary<string, string>? cache)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0)
        {
            return "";
        }
        if (cache is null)
        {
            return Mask(text);
        }
        if (cache.TryGetValue(text, out string? direct))
        {
            return direct;
        }
        string afterDt = text.Length >= 19 && text.AsSpan().Contains('-') && text.AsSpan().Contains(':')
            ? DateTime().Replace(text, "<ts>")
            : text;
        if (!ReferenceEquals(afterDt, text) && cache.TryGetValue(afterDt, out string? cached))
        {
            return cached;
        }
        string masked = MaskAfterDateTime(afterDt);
        if (cache.Count < 512)
        {
            cache[afterDt] = masked;
        }
        return masked;
    }

    private static string MaskAfterDateTime(string text)
    {
        ReadOnlySpan<char> span = text.AsSpan();
        bool hasDigit = span.ContainsAnyInRange('0', '9');
        string s = text;
        if (hasDigit)
        {
            bool hasColon = span.Contains(':');
            bool hasDash = span.Contains('-');
            if (hasDash || span.Contains('/')) s = Date().Replace(s, "<ts>");
            if (hasColon) s = Time().Replace(s, "<ts>");
            if (hasDash && s.Length >= 36) s = Guid().Replace(s, "<guid>");
            if (s.AsSpan().Contains('.')) s = IPv4().Replace(s, "<ip>");
            if (hasColon) s = IPv6().Replace(s, "<ip>");
            if (s.Length >= 3) s = Hex().Replace(s, "<hex>");
            s = Number().Replace(s, "<num>");
        }
        else if (span.Contains(':'))
        {
            s = IPv6().Replace(s, "<ip>");
            if (s.Length >= 8) s = Hex().Replace(s, "<hex>");
        }
        else if (s.Length >= 8)
        {
            s = Hex().Replace(s, "<hex>");
        }
        return s.ToLowerInvariant();
    }

    /// <summary>The tokens of masked text: placeholders, and runs of letters and digits.</summary>
    public static IEnumerable<string> Tokens(string masked)
    {
        foreach (Match m in Token().Matches(masked))
        {
            yield return m.Value;
        }
    }

    [GeneratedRegex(@"[0-9]{4}-[0-9]{2}-[0-9]{2}[T ][0-9]{2}:[0-9]{2}:[0-9]{2}(?:[.,][0-9]+)?(?:Z|[+-][0-9]{2}:?[0-9]{2})?", RegexOptions.CultureInvariant)]
    private static partial Regex DateTime();

    [GeneratedRegex(@"[0-9]{4}[-/][0-9]{2}[-/][0-9]{2}", RegexOptions.CultureInvariant)]
    private static partial Regex Date();

    [GeneratedRegex(@"[0-9]{1,2}:[0-9]{2}:[0-9]{2}(?:[.,][0-9]+)?", RegexOptions.CultureInvariant)]
    private static partial Regex Time();

    [GeneratedRegex(@"[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}", RegexOptions.CultureInvariant)]
    private static partial Regex Guid();

    [GeneratedRegex(@"(?<![0-9.])(?:[0-9]{1,3}\.){3}[0-9]{1,3}(?![0-9.])", RegexOptions.CultureInvariant)]
    private static partial Regex IPv4();

    [GeneratedRegex(@"(?<![0-9A-Fa-f:])(?:[0-9A-Fa-f]{1,4}:){2,7}[0-9A-Fa-f]{1,4}(?![0-9A-Fa-f:])", RegexOptions.CultureInvariant)]
    private static partial Regex IPv6();

    [GeneratedRegex(@"0[xX][0-9A-Fa-f]+|(?<![0-9A-Za-z])[0-9A-Fa-f]{8,}(?![0-9A-Za-z])", RegexOptions.CultureInvariant)]
    private static partial Regex Hex();

    [GeneratedRegex(@"[0-9]+(?:\.[0-9]+)?", RegexOptions.CultureInvariant)]
    private static partial Regex Number();

    [GeneratedRegex(@"<(?:ts|guid|ip|hex|num)>|[\p{L}\p{N}]+", RegexOptions.CultureInvariant)]
    private static partial Regex Token();
}
