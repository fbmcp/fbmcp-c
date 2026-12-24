// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text;
using Fbmcp.Api.Core.Reports;
using Fbmcp.Api.Core.ReportDocuments;

namespace Fbmcp.Api.Core.AutoReports;

/// <summary>Numbers and phrases of the automatic reports, the same on every machine.</summary>
internal static class ReportWords
{
    private static readonly CultureInfo C = CultureInfo.InvariantCulture;

    public static string Count(double n) => n.ToString("#,0", C);

    /// <summary>A number with as many decimals as its size needs: 6,678,632 or 12.4 or 0.45.</summary>
    public static string Number(double v) => Math.Abs(v) switch
    {
        >= 1000 => v.ToString("#,0", C),
        >= 10 => v.ToString("0.#", C),
        _ => v.ToString("0.##", C),
    };

    /// <summary>A measure's value in the format its field names.</summary>
    public static string Value(double v, ReportField f) => f.Format switch
    {
        "percent" => Number(f.Unit is "percent" or "%" ? v : v * 100) + "%",
        "currency" => f.Unit is { } unit ? $"{Number(v)} {unit}" : Number(v),
        "integer" when f.Agg is "sum" or "count" => Count(v),
        _ => Number(v),
    };

    /// <summary>A length of time: "118 hours", "35 minutes", "12 seconds".</summary>
    public static string Length(long ms)
    {
        double hours = ms / 3_600_000d, minutes = ms / 60_000d, seconds = ms / 1000d;
        return hours >= 1.95 ? $"{Number(Math.Round(hours, hours >= 10 ? 0 : 1))} hours"
            : minutes >= 1.95 ? $"{Count(minutes)} minutes"
            : seconds >= 1.95 ? $"{Count(seconds)} seconds"
            : $"{Count(ms)} ms";
    }

    public static string Hours(long ms) => Number(ms / 3_600_000d);

    /// <summary>A share, 0-1, as a percentage; a small one never reads as 0%.</summary>
    public static string Share(double share) => share is > 0 and < 0.001 ? "under 0.1%" : (share * 100).ToString("0.#", C) + "%";

    /// <summary>"+12%", "-5%" or "unchanged"; null when there is nothing to compare with.</summary>
    public static string? Change(double? pct) => pct is not { } p ? null
        : Math.Round(p) == 0 ? "unchanged"
        : (p > 0 ? "+" : "") + Math.Round(p).ToString("#,0", C) + "%";

    public static string Plural(double n, string one, string many) => n == 1 ? one : many;

    /// <summary>"Terminal" as "terminals", "Property" as "properties".</summary>
    public static string Many(string word)
    {
        string w = Lower(word);
        return w.EndsWith('y') && w.Length > 1 && !"aeiou".Contains(w[^2], StringComparison.Ordinal) ? w[..^1] + "ies"
            : w.EndsWith('s') ? w : w + "s";
    }

    /// <summary>The word in lower case, unless it is an abbreviation ("ATM").</summary>
    public static string Lower(string word) =>
        word.Length > 1 && char.IsUpper(word[1]) ? word : word.ToLowerInvariant();

    /// <summary>Days in words: "16–18 May 2025, 20 May 2025".</summary>
    public static string Days(IReadOnlyList<ReportSpan> spans, int max = 5) =>
        string.Join(", ", spans.Take(max).Select(s => new ReportSpanDays(s.From, s.To).Words))
        + (spans.Count > max ? $" and {Count(spans.Count - max)} more" : "");

    /// <summary>Text from the data on one line, without the marks that daph reads as bold.</summary>
    public static string Plain(string? s)
    {
        string line = string.Join(' ', (s ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Replace("**", "", StringComparison.Ordinal);
        return line.Length <= 120 ? line : line[..119] + "…";
    }

    /// <summary>
    /// The report as plain text: the only thing the AI summary is written from, and what its numbers are checked against.
    /// </summary>
    public static string Facts(IEnumerable<ReportBlock> blocks, int max)
    {
        var text = new StringBuilder();
        foreach (ReportBlock b in blocks)
        {
            if (b.Ai == true) continue;
            switch (b.Type)
            {
                case "heading":
                    text.Append('\n').Append(b.Text).Append('\n');
                    break;
                case "text":
                    text.Append(b.Text).Append('\n');
                    break;
                case "kpis":
                    foreach (ReportKpi k in b.Kpis ?? []) text.Append("- ").Append(k.Label).Append(": ").Append(k.Value).Append(k.Note is null ? "" : $" ({k.Note})").Append('\n');
                    break;
                case "table":
                    text.Append(string.Join(" | ", b.Columns ?? [])).Append('\n');
                    foreach (IReadOnlyList<string> row in b.Rows ?? []) text.Append(string.Join(" | ", row)).Append('\n');
                    break;
            }
        }
        string all = text.ToString().Trim();
        if (all.Length <= max) return all;
        // Whole lines only: a number cut in half would read as another one.
        int end = all.LastIndexOf('\n', max);
        return all[..(end > 0 ? end : max)];
    }
}
