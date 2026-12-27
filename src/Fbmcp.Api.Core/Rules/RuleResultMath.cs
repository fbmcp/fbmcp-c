// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

namespace Fbmcp.Api.Core.Rules;

/// <summary>
/// One case of a rule: a flow instance or a stretch past a limit. <see cref="DurationMs"/> is null when the case has no end
/// (it timed out); for an open one it is the length so far. <see cref="Impact"/> is the sum or the change;
/// <see cref="ImpactFrom"/> the earlier number of a change, or the same dates last year of a sum.
/// </summary>
internal sealed record RuleCase(
    DateTimeOffset Start, long? DurationMs, string Outcome, string? Group, string? Terminal, long? RowId,
    double? Impact, double? ImpactFrom, int? Buckets, int Missing, double? Worst, IReadOnlyDictionary<string, string?> Values)
{
    public DateTimeOffset? End => DurationMs is { } d ? Start.AddMilliseconds(d) : null;
}

internal sealed record RuleImpactStats(long Count, double Sum, double? Median, double? MedianPct, long Below, double? Before);

/// <summary>Results of one group (or all): cases, how long they lasted, how much of the watched time that is, and the impact.</summary>
internal sealed record RuleGroup(
    string? Key, long Cases, IReadOnlyDictionary<string, long> Outcomes, long TotalMs, long BadMs, long? MedianMs, long? MaxMs,
    long? WatchedMs, long? CaseBuckets, long? WatchedBuckets, RuleImpactStats? Impact);

internal sealed record RuleTrendPoint(
    DateTimeOffset Start, long Cases, IReadOnlyDictionary<string, long> Outcomes, long TotalMs, double? MedianMs, double? Impact);

/// <summary>What is known of the time a group was watched: its first and last data, and for condition rules the buckets with data.</summary>
internal sealed record RuleWatched(DateTimeOffset From, DateTimeOffset To, IReadOnlyList<DateTimeOffset>? Buckets = null);

internal sealed record RuleResult(
    DateTimeOffset? From, DateTimeOffset? To, RuleGroup Total, IReadOnlyList<RuleGroup> Groups, int GroupCount, string TrendBucket,
    IReadOnlyList<RuleTrendPoint> Trend, IReadOnlyList<RuleCase> Items);

/// <summary>Turns cases into the numbers of a rule's section. Pure.</summary>
internal static class RuleResultMath
{
    /// <param name="all">Cases that may touch the range; the ones that do not are dropped here.</param>
    /// <param name="watched">The time each group was watched; empty when it is not known.</param>
    public static RuleResult Build(
        IEnumerable<RuleCase> all, RuleDisplay display, IReadOnlyDictionary<string, RuleWatched> watched,
        DateTimeOffset? from, DateTimeOffset? to, int maxItems, int maxGroups)
    {
        List<RuleCase> cases = [.. all.Where(c =>
            !display.IsHidden(c.Outcome)
            && (to is not { } t || c.Start < t)
            && (from is not { } f || c.Start >= f || c.End > f)
            && (display.MinLengthMs is not { } min || c.DurationMs >= min))];

        DateTimeOffset? lo = from ?? Min(cases.Select(c => c.Start).Concat(watched.Values.Select(w => w.From)));
        DateTimeOffset? hi = to ?? Max(cases.Select(c => c.End ?? c.Start).Concat(watched.Values.Select(w => w.To)));
        RuleGroup total = Group(null, cases, watched.Values);

        RuleGroup[] groups = [];
        if (display.SplitBy is not null)
        {
            ILookup<string?, RuleCase> by = cases.ToLookup(c => c.Group, StringComparer.Ordinal);
            // A group that was watched and had no case is a result too: nothing happened there.
            groups = [.. by.Select(g => g.Key).Concat(watched.Keys).Distinct(StringComparer.Ordinal)
                .Select(k => Group(k, [.. by[k]], k is not null && watched.TryGetValue(k, out RuleWatched? w) ? [w] : []))
                .Where(g => g.Cases > 0 || g.WatchedMs > 0)
                .OrderByDescending(g => g.Cases).ThenBy(g => g.Key, StringComparer.Ordinal)];
        }
        string bucket = TrendBucketOf(lo, hi);
        return new RuleResult(lo, hi, total, [.. groups.Take(maxGroups)], groups.Length, bucket,
            lo is { } a && hi is { } b ? Trend(cases, a, b, bucket) : [],
            [.. cases.OrderByDescending(c => c.DurationMs ?? -1).ThenByDescending(c => c.Start).Take(maxItems)]);

        RuleGroup Group(string? key, IReadOnlyList<RuleCase> mine, IEnumerable<RuleWatched> times)
        {
            long totalMs = 0, badMs = 0;
            foreach (RuleCase c in mine)
            {
                long ms = Overlap(c.Start, c.End, from, to);
                totalMs += ms;
                if (display.IsBad(c.Outcome)) badMs += ms;
            }
            long[] lengths = [.. mine.Where(c => c.DurationMs is not null).Select(c => c.DurationMs!.Value).Order()];
            RuleWatched[] known = [.. times];
            long? watchedBuckets = known.Any(w => w.Buckets is not null) ? known.Sum(w => w.Buckets?.LongCount(InRange) ?? 0) : null;
            return new RuleGroup(key, mine.Count, CountOutcomes(mine), totalMs, badMs,
                lengths.Length == 0 ? null : (long)Median(lengths), lengths.Length == 0 ? null : lengths[^1],
                known.Length == 0 ? null : known.Sum(w => Overlap(w.From, w.To, from, to)),
                watchedBuckets is null ? null : mine.Sum(c => (long)(c.Buckets ?? 0)), watchedBuckets, Impact(mine, display.Impact));
        }

        bool InRange(DateTimeOffset t) => (from is not { } f || t >= f) && (to is not { } x || t < x);
    }

    private static RuleImpactStats? Impact(IReadOnlyList<RuleCase> cases, RuleImpact? impact)
    {
        if (impact is null) return null;
        RuleCase[] with = [.. cases.Where(c => c.Impact is not null)];
        if (with.Length == 0) return new RuleImpactStats(0, 0, null, null, 0, null);
        double[] values = [.. with.Select(c => c.Impact!.Value).Order()];
        double[] pct = impact.Change ? [.. with.Where(c => c.ImpactFrom > 0).Select(c => c.Impact!.Value / c.ImpactFrom!.Value).Order()] : [];
        // The two sides must cover the same cases, or the comparison is not one.
        double? before = !impact.Change && with.All(c => c.ImpactFrom is not null) ? with.Sum(c => c.ImpactFrom!.Value) : null;
        return new RuleImpactStats(with.Length, values.Sum(), Median(values), pct.Length == 0 ? null : Median(pct), values.LongCount(v => v < 0), before);
    }

    private static List<RuleTrendPoint> Trend(List<RuleCase> cases, DateTimeOffset from, DateTimeOffset to, string bucket)
    {
        var points = new List<RuleTrendPoint>();
        ILookup<DateTimeOffset, RuleCase> started = cases.ToLookup(c => Floor(c.Start < from ? from : c.Start, bucket));
        var ms = new Dictionary<DateTimeOffset, long>();
        foreach (RuleCase c in cases)
        {
            if (c.End is not { } end) continue;
            if (end > to) end = to;
            for (DateTimeOffset at = Floor(c.Start < from ? from : c.Start, bucket); at < end; at = Next(at, bucket))
            {
                ms[at] = ms.GetValueOrDefault(at) + Overlap(c.Start < from ? from : c.Start, end, at, Next(at, bucket));
            }
        }
        for (DateTimeOffset at = Floor(from, bucket); at < to || at == Floor(from, bucket); at = Next(at, bucket))
        {
            RuleCase[] mine = [.. started[at]];
            double[] lengths = [.. mine.Where(c => c.DurationMs is not null).Select(c => (double)c.DurationMs!.Value).Order()];
            double[] impacts = [.. mine.Where(c => c.Impact is not null).Select(c => c.Impact!.Value).Order()];
            points.Add(new RuleTrendPoint(at, mine.Length, CountOutcomes(mine), ms.GetValueOrDefault(at),
                lengths.Length == 0 ? null : Median(lengths), impacts.Length == 0 ? null : Median(impacts)));
        }
        return points;
    }

    /// <summary>The trend's step: at most about 60 points.</summary>
    internal static string TrendBucketOf(DateTimeOffset? from, DateTimeOffset? to)
    {
        double days = from is { } f && to is { } t ? (t - f).TotalDays : 0;
        return days <= 2 ? "hour" : days <= 62 ? "day" : days <= 420 ? "week" : days <= 365 * 6 ? "month" : "year";
    }

    internal static DateTimeOffset Floor(DateTimeOffset t, string bucket)
    {
        DateTime u = t.UtcDateTime;
        DateTime at = bucket switch
        {
            "hour" => u.Date.AddHours(u.Hour),
            "week" => u.Date.AddDays(-(((int)u.DayOfWeek + 6) % 7)),
            "month" => new DateTime(u.Year, u.Month, 1),
            "year" => new DateTime(u.Year, 1, 1),
            _ => u.Date,
        };
        return new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc));
    }

    private static DateTimeOffset Next(DateTimeOffset t, string bucket) => bucket switch
    {
        "hour" => t.AddHours(1),
        "week" => t.AddDays(7),
        "month" => t.AddMonths(1),
        "year" => t.AddYears(1),
        _ => t.AddDays(1),
    };

    private static Dictionary<string, long> CountOutcomes(IEnumerable<RuleCase> cases) =>
        cases.GroupBy(c => c.Outcome, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.LongCount(), StringComparer.Ordinal);

    internal static long Overlap(DateTimeOffset start, DateTimeOffset? end, DateTimeOffset? from, DateTimeOffset? to)
    {
        if (end is not { } e) return 0;
        DateTimeOffset a = from is { } f && f > start ? f : start, b = to is { } t && t < e ? t : e;
        return b > a ? (long)(b - a).TotalMilliseconds : 0;
    }

    private static double Median(double[] sorted) =>
        sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2;

    private static double Median(long[] sorted) => Median([.. sorted.Select(v => (double)v)]);

    private static DateTimeOffset? Min(IEnumerable<DateTimeOffset> times) => times.Select(t => (DateTimeOffset?)t).Min();

    private static DateTimeOffset? Max(IEnumerable<DateTimeOffset> times) => times.Select(t => (DateTimeOffset?)t).Max();
}
