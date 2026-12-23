// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json.Nodes;

namespace Fbmcp.Api.Core.Rules;

/// <summary>A limit of a condition rule. With <see cref="CompareTo"/> usual or lastYear, <see cref="Value"/> is a factor.</summary>
internal sealed record ConditionLimit(bool Below, double Value, string CompareTo);

/// <summary>A condition rule as configured (fbmcp-w docs/features/rules.md): when was a value past its limit?</summary>
internal sealed record ConditionSpec(
    string Name, string? Field, string Agg, string? By, string Bucket, IReadOnlySet<DayOfWeek> Weekdays,
    IReadOnlyDictionary<string, string> Where, ConditionLimit Start, ConditionLimit? End, int UsualDays, int MinBuckets)
{
    private static readonly string[] Aggs = ["avg", "sum", "min", "max", "count"], Buckets = ["hour", "day", "month"], Bases = ["fixed", "usual", "lastYear"];
    private static readonly string[] Days = ["sun", "mon", "tue", "wed", "thu", "fri", "sat"];

    /// <summary>The rule, or null when the config is not usable (fbmcp-w's validator refuses it with the reason).</summary>
    public static ConditionSpec? Read(JsonNode? node)
    {
        if (node is not JsonObject o || RuleDisplay.Text(o["name"]) is not { } name || !RuleNames.IsValid(name)) return null;
        string agg = RuleDisplay.Text(o["agg"]) ?? "avg", bucket = RuleDisplay.Text(o["bucket"]) ?? "day";
        string? field = RuleDisplay.Text(o["field"]);
        if (!Aggs.Contains(agg) || !Buckets.Contains(bucket) || (agg != "count" && field is null)) return null;
        if (Limit(o["start"]) is not { } start) return null;
        ConditionLimit? end = o["end"] is null ? null : Limit(o["end"]);
        if (o["end"] is not null && end is null) return null;
        var weekdays = new HashSet<DayOfWeek>();
        foreach (JsonNode? d in o["weekdays"] as JsonArray ?? [])
        {
            int i = Array.IndexOf(Days, RuleDisplay.Text(d));
            if (i < 0) return null;
            weekdays.Add((DayOfWeek)i);
        }
        var where = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach ((string k, JsonNode? v) in o["where"] as JsonObject ?? [])
        {
            if (RuleDisplay.Text(v) is not { } value) return null;
            where[k] = value;
        }
        return new ConditionSpec(name, field, agg, RuleDisplay.Text(o["by"]), bucket, weekdays, where, start, end,
            Math.Clamp(Int(o["usualDays"]) ?? 30, 2, 366), Math.Clamp(Int(o["minBuckets"]) ?? 1, 1, 10_000));

        static ConditionLimit? Limit(JsonNode? n)
        {
            if (n is not JsonObject l || l["value"] is not JsonValue v || !v.TryGetValue(out double value) || !double.IsFinite(value)) return null;
            string op = RuleDisplay.Text(l["op"]) ?? "below", to = RuleDisplay.Text(l["compareTo"]) ?? "fixed";
            return op is "below" or "above" && Bases.Contains(to) ? new ConditionLimit(op == "below", value, to) : null;
        }
        static int? Int(JsonNode? n) => n is JsonValue v && v.TryGetValue(out int i) ? i : null;
    }
}

/// <summary>
/// One stretch of buckets past the limit. Buckets are numbered as <see cref="ConditionRule.IndexOf"/> does; both ends are
/// included. <see cref="Missing"/> buckets inside it have no data, or nothing to compare with: they are never taken as zero.
/// </summary>
internal sealed record ConditionCase(long First, long Last, int Buckets, int Missing, bool Open, double Worst, double Mean);

/// <summary>Evaluates a condition rule over one series: a pure function of the stored values.</summary>
internal static class ConditionRule
{
    /// <summary>More buckets than this without data in a row end a case: nothing is known about what happened there.</summary>
    public const int MaxGap = 3;

    public static List<ConditionCase> Evaluate(ConditionSpec spec, IReadOnlyDictionary<long, double> values)
    {
        var cases = new List<ConditionCase>();
        if (values.Count == 0) return cases;
        long first = values.Keys.Min(), last = values.Keys.Max();
        bool needUsual = spec.Start.CompareTo == "usual" || spec.End?.CompareTo == "usual";
        var usual = new UsualValue(spec, needUsual);

        long caseFirst = 0, caseLast = 0;
        int buckets = 0, missing = 0, gap = 0;
        double worst = 0, sum = 0;
        for (long i = first; i <= last; i++)
        {
            if (!Watched(spec, i)) continue;
            if (!values.TryGetValue(i, out double v))
            {
                if (buckets > 0 && ++gap > MaxGap) Close(open: false, gap: true);
                continue;
            }
            double? baseline = usual.Before(i);
            if (buckets == 0)
            {
                if (Past(spec.Start, i, v, baseline) == true)
                {
                    caseFirst = i;
                    missing = 0;
                    worst = v;
                    sum = 0;
                    Take(i, v);
                }
            }
            else
            {
                bool? ended = spec.End is { } end ? Past(end, i, v, baseline) : !Past(spec.Start, i, v, baseline);
                if (ended == true)
                {
                    Close(open: false, gap: gap > 0);
                }
                else
                {
                    missing += gap + (ended is null ? 1 : 0);
                    Take(i, v);
                }
            }
            gap = 0;
            usual.Add(i, v);
        }
        if (buckets > 0) Close(open: true, gap: false);
        return cases;

        void Take(long i, double v)
        {
            caseLast = i;
            buckets++;
            sum += v;
            worst = spec.Start.Below ? Math.Min(worst, v) : Math.Max(worst, v);
        }

        void Close(bool open, bool gap)
        {
            if (buckets >= spec.MinBuckets)
                cases.Add(new ConditionCase(caseFirst, caseLast, buckets, missing + (gap ? 1 : 0), open, worst, sum / buckets));
            buckets = 0;
        }

        // Null when there is nothing to compare with.
        bool? Past(ConditionLimit l, long i, double v, double? median)
        {
            double limit = l.Value;
            if (l.CompareTo != "fixed")
            {
                double? against = l.CompareTo == "usual" ? median : values.TryGetValue(YearBefore(spec.Bucket, i), out double y) ? y : null;
                if (against is not > 0) return null;
                limit *= against.Value;
            }
            return l.Below ? v < limit : v > limit;
        }
    }

    /// <summary>Whether the rule looks at this bucket at all (its weekdays). Buckets it does not look at never break a case.</summary>
    public static bool Watched(ConditionSpec spec, long i) =>
        spec.Weekdays.Count == 0 || spec.Bucket == "month" || spec.Weekdays.Contains(StartOf(spec.Bucket, i).DayOfWeek);

    public static DateTimeOffset StartOf(string bucket, long i) => bucket switch
    {
        "hour" => DateTimeOffset.UnixEpoch.AddHours(i),
        "month" => new DateTimeOffset((int)(i / 12), (int)(i % 12) + 1, 1, 0, 0, 0, TimeSpan.Zero),
        _ => DateTimeOffset.UnixEpoch.AddDays(i),
    };

    public static long IndexOf(string bucket, DateTimeOffset t) => bucket switch
    {
        "hour" => (long)Math.Floor((t - DateTimeOffset.UnixEpoch).TotalHours),
        "month" => (long)t.UtcDateTime.Year * 12 + t.UtcDateTime.Month - 1,
        _ => (long)Math.Floor((t - DateTimeOffset.UnixEpoch).TotalDays),
    };

    /// <summary>The bucket of the query engine's time key (yyyy-MM, yyyy-MM-dd or an hour in UTC).</summary>
    public static long? Parse(string bucket, string? key)
    {
        if (string.IsNullOrEmpty(key)) return null;
        return DateTimeOffset.TryParse(bucket == "month" ? key + "-01" : key, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset t) ? IndexOf(bucket, t) : null;
    }

    public static long YearBefore(string bucket, long i) =>
        bucket == "month" ? i - 12 : IndexOf(bucket, StartOf(bucket, i).AddYears(-1));

    /// <summary>
    /// The median of the watched values of the days before a bucket, kept sorted while the window slides. Null while less
    /// than half of the window has data: a value has no "usual" yet.
    /// </summary>
    private sealed class UsualValue(ConditionSpec spec, bool needed)
    {
        private readonly long _span = spec.UsualDays * (spec.Bucket == "hour" ? 24L : 1);
        private readonly int _least = Math.Max(3, (int)(spec.UsualDays * (spec.Bucket == "hour" ? 24L : 1)
            * (spec.Weekdays.Count == 0 ? 7 : spec.Weekdays.Count) / 7 / 2));
        private readonly Queue<(long I, double V)> _window = new();
        private readonly List<double> _sorted = [];

        public double? Before(long i)
        {
            if (!needed) return null;
            while (_window.TryPeek(out (long I, double V) old) && old.I < i - _span)
            {
                _window.Dequeue();
                _sorted.RemoveAt(_sorted.BinarySearch(old.V));
            }
            int n = _sorted.Count;
            if (n < _least) return null;
            return n % 2 == 1 ? _sorted[n / 2] : (_sorted[n / 2 - 1] + _sorted[n / 2]) / 2;
        }

        public void Add(long i, double v)
        {
            if (!needed) return;
            _window.Enqueue((i, v));
            int at = _sorted.BinarySearch(v);
            _sorted.Insert(at < 0 ? ~at : at, v);
        }
    }
}
