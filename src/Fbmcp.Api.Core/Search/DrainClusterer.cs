// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Fbmcp.Api.Core.Search;

internal sealed record PatternInputLine(DateTimeOffset? Ts, string Message, string? Source);

internal sealed record LogPatternCluster(
    string Id,
    string Template,
    int Count,
    double Share,
    int BaselineCount,
    double? Lift,
    bool IsNew,
    string Sample,
    IReadOnlyList<string> Sources,
    IReadOnlyList<int> Buckets);

internal sealed record LogPatternResult(int TotalLines, IReadOnlyList<LogPatternCluster> Clusters);

/// <summary>In-process Drain-style log template clusterer used when fbmcp-ml is not configured.</summary>
internal static partial class DrainClusterer
{
    private const string Wildcard = "<*>";
    private const int SparkBuckets = 12;

    public static string Mask(string message)
    {
        string text = message.Trim();
        text = UuidRx().Replace(text, "<UUID>");
        text = IsoTsRx().Replace(text, "<TS>");
        text = IpRx().Replace(text, "<IP>");
        text = HexRx().Replace(text, "<HEX>");
        text = UrlRx().Replace(text, "<URL>");
        text = PathRx().Replace(text, "<PATH>");
        text = NumRx().Replace(text, "<NUM>");
        return text;
    }

    public static LogPatternResult Cluster(
        IReadOnlyList<PatternInputLine> lines,
        IReadOnlyList<PatternInputLine> baselineLines,
        int maxClusters = 40,
        double similarity = 0.5)
    {
        int total = lines.Count;
        if (total == 0) return new(0, []);

        var buckets = new Dictionary<(int Len, string T0, string T1), List<ClusterState>>();
        long minMs = long.MaxValue, maxMs = long.MinValue;

        foreach (PatternInputLine line in lines)
        {
            string[] tokens = Tokenize(Mask(line.Message));
            (int, string, string) key = KeyOf(tokens);
            if (!buckets.TryGetValue(key, out List<ClusterState>? group))
            {
                group = [];
                buckets[key] = group;
            }
            ClusterState? best = FindBest(group, tokens, similarity);
            if (best is null)
            {
                best = new ClusterState([.. tokens], line.Message.Trim());
                group.Add(best);
            }
            else
            {
                for (int i = 0; i < best.Tokens.Length; i++)
                {
                    if (!string.Equals(best.Tokens[i], tokens[i], StringComparison.Ordinal))
                        best.Tokens[i] = Wildcard;
                }
            }
            best.Count++;
            if (!string.IsNullOrWhiteSpace(line.Source)) best.Sources.Add(line.Source);
            if (line.Ts is { } ts)
            {
                long ms = ts.ToUnixTimeMilliseconds();
                best.Timestamps.Add(ms);
                if (ms < minMs) minMs = ms;
                if (ms > maxMs) maxMs = ms;
            }
        }

        var baselineCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        bool hasBaseline = baselineLines.Count > 0;
        foreach (PatternInputLine bl in baselineLines)
        {
            string[] tokens = Tokenize(Mask(bl.Message));
            if (!buckets.TryGetValue(KeyOf(tokens), out List<ClusterState>? group)) continue;
            ClusterState? best = FindBest(group, tokens, similarity);
            if (best is null) continue;
            string tpl = string.Join(' ', best.Tokens);
            baselineCounts[tpl] = baselineCounts.GetValueOrDefault(tpl) + 1;
        }

        List<ClusterState> ranked = [.. buckets.Values.SelectMany(g => g).OrderByDescending(c => c.Count).Take(Math.Clamp(maxClusters, 1, 200))];
        var items = new List<LogPatternCluster>(ranked.Count);
        foreach (ClusterState cl in ranked)
        {
            string tpl = string.Join(' ', cl.Tokens);
            int baseCnt = baselineCounts.GetValueOrDefault(tpl, 0);
            double share = (double)cl.Count / total;
            double? lift = null;
            if (hasBaseline && baseCnt > 0 && baselineLines.Count > 0)
            {
                double baseShare = (double)baseCnt / baselineLines.Count;
                if (baseShare > 0) lift = Math.Round(share / baseShare, 2);
            }
            bool isNew = hasBaseline && baseCnt == 0;
            string id = "p_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(tpl)).AsSpan(0, 5));
            items.Add(new LogPatternCluster(
                id,
                tpl,
                cl.Count,
                Math.Round(share, 4),
                baseCnt,
                lift,
                isNew,
                cl.Sample.Length > 400 ? cl.Sample[..400] : cl.Sample,
                [.. cl.Sources.Order(StringComparer.Ordinal).Take(10)],
                Sparkline(cl.Timestamps, minMs, maxMs)));
        }
        return new(total, items);
    }

    private sealed class ClusterState(string[] tokens, string sample)
    {
        public string[] Tokens { get; } = tokens;
        public string Sample { get; } = sample;
        public int Count { get; set; }
        public HashSet<string> Sources { get; } = new(StringComparer.Ordinal);
        public List<long> Timestamps { get; } = [];
    }

    private static string[] Tokenize(string masked)
    {
        string[] parts = masked.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 0 ? ["<EMPTY>"] : parts;
    }

    private static bool IsPlaceholder(string tok) => tok.Length >= 2 && tok[0] == '<' && tok[^1] == '>';

    private static (int, string, string) KeyOf(string[] tokens)
    {
        string t0 = tokens.Length == 0 || IsPlaceholder(tokens[0]) ? Wildcard : tokens[0];
        string t1 = tokens.Length < 2 || IsPlaceholder(tokens[1]) ? Wildcard : tokens[1];
        return (tokens.Length, t0, t1);
    }

    private static ClusterState? FindBest(List<ClusterState> group, string[] tokens, double minSim)
    {
        ClusterState? best = null;
        double bestSim = -1;
        foreach (ClusterState cl in group)
        {
            int matches = 0;
            for (int i = 0; i < cl.Tokens.Length; i++)
            {
                if (cl.Tokens[i] == tokens[i] || cl.Tokens[i] == Wildcard) matches++;
            }
            double sim = (double)matches / cl.Tokens.Length;
            if (sim >= minSim && sim > bestSim)
            {
                best = cl;
                bestSim = sim;
            }
        }
        return best;
    }

    private static int[] Sparkline(List<long> timestamps, long minMs, long maxMs)
    {
        if (timestamps.Count == 0 || maxMs <= minMs) return [];
        int[] bins = new int[SparkBuckets];
        double span = maxMs - minMs;
        foreach (long ts in timestamps)
        {
            int idx = (int)(((ts - minMs) / span) * SparkBuckets);
            if (idx >= SparkBuckets) idx = SparkBuckets - 1;
            else if (idx < 0) idx = 0;
            bins[idx]++;
        }
        return bins;
    }

    [GeneratedRegex(@"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b", RegexOptions.CultureInvariant)]
    private static partial Regex UuidRx();

    [GeneratedRegex(@"\b\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}:\d{2}(?:\.\d+)?(?:Z|[+-]\d{2}:?\d{2})?\b", RegexOptions.CultureInvariant)]
    private static partial Regex IsoTsRx();

    [GeneratedRegex(@"\b(?:\d{1,3}\.){3}\d{1,3}(?::\d+)?\b", RegexOptions.CultureInvariant)]
    private static partial Regex IpRx();

    [GeneratedRegex(@"\b(?:0x[0-9a-fA-F]+|[0-9a-fA-F]{16,})\b", RegexOptions.CultureInvariant)]
    private static partial Regex HexRx();

    [GeneratedRegex(@"https?://\S+", RegexOptions.CultureInvariant)]
    private static partial Regex UrlRx();

    [GeneratedRegex(@"(?<![A-Za-z0-9_])(?:/[A-Za-z0-9._-]+){2,}", RegexOptions.CultureInvariant)]
    private static partial Regex PathRx();

    [GeneratedRegex(@"\b-?\d+(?:\.\d+)?(?:ms|s|us|ns|kb|mb|gb|%)?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NumRx();
}
