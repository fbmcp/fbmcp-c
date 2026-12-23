// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Globalization;
using Fbmcp.Api.Core.Query;
using Fbmcp.Api.Core.Segments;
using Fbmcp.Api.Data;

namespace Fbmcp.Api.Core.Rules;

/// <summary>A condition rule's cases over all the stored data, and the buckets each group has data for.</summary>
internal sealed record ConditionAnswer(IReadOnlyList<RuleCase> Cases, IReadOnlyDictionary<string, RuleWatched> Watched);

/// <summary>
/// The answers of condition rules until new rows arrive. Overview, reports, dashboards and totals ask for the same ones.
/// </summary>
internal sealed class ConditionMemo(SegmentCatalog catalog)
{
    private const int MaxEntries = 256;
    private readonly ConcurrentDictionary<string, ConditionAnswer> _answers = new(StringComparer.Ordinal);
    private long _version = -1;

    public async Task<ConditionAnswer> GetAsync(string key, Func<Task<ConditionAnswer>> load)
    {
        long version = catalog.Version;
        if (Interlocked.Exchange(ref _version, version) != version || _answers.Count > MaxEntries) _answers.Clear();
        key = version.ToString(CultureInfo.InvariantCulture) + ":" + key;
        if (_answers.TryGetValue(key, out ConditionAnswer? hit)) return hit;
        ConditionAnswer answer = await load();
        _answers[key] = answer;
        return answer;
    }
}

/// <summary>
/// Evaluates condition rules on the stored rows (docs/features/rules.md). Always over the whole history, so a case is not cut
/// at the edge of the range asked for and "usual" and "last year" have something to compare with; readers pick their range.
/// </summary>
internal sealed class ConditionCases(PostgresFc2QueryEngine engine, ConditionMemo memo)
{
    /// <summary>The key of a case without a <c>by</c> field in <see cref="ConditionAnswer.Watched"/>.</summary>
    public const string Everything = "";

    private const string Value = "v", Impact = "i";

    /// <param name="config">The rule as configured, part of the memo key: a changed rule is another question.</param>
    /// <exception cref="QueryRefusedException">A field is personal or its name is not valid.</exception>
    public Task<ConditionAnswer> LoadAsync(string workflow, ConditionSpec spec, RuleImpact? impact, string config, CancellationToken ct) =>
        memo.GetAsync(workflow + "\u001f" + config, () => EvaluateAsync(workflow, spec, impact, ct));

    private async Task<ConditionAnswer> EvaluateAsync(string workflow, ConditionSpec spec, RuleImpact? impact, CancellationToken ct)
    {
        var metrics = new List<QueryMetric> { new(spec.Field, spec.Agg, Value) };
        if (impact is not null) metrics.Add(new QueryMetric(impact.Field, "sum", Impact));
        var groupBy = new List<QueryGroupBy> { new("@time", null, spec.Bucket) };
        if (spec.By is not null) groupBy.Add(new QueryGroupBy(spec.By, null, null));
        QueryResponse r = await engine.ExecuteUnpagedAsync(new QueryRequest(
            workflow, GroupBy: groupBy, Metrics: metrics, SortBy: "group0", Desc: false,
            Filters: [.. spec.Where.Select(w => new QueryFilter(w.Key, "eq", w.Value))]), ct);

        var cases = new List<RuleCase>();
        var watched = new Dictionary<string, RuleWatched>(StringComparer.Ordinal);
        foreach (IGrouping<string?, QueryResultRow> g in r.Rows.GroupBy(x => spec.By is null ? Everything : x.Keys[1], StringComparer.Ordinal))
        {
            // Rows without the field belong to no case: there is nothing to call them.
            if (g.Key is null) continue;
            var values = new Dictionary<long, double>();
            var impacts = new Dictionary<long, double>();
            foreach (QueryResultRow row in g)
            {
                if (ConditionRule.Parse(spec.Bucket, row.Keys[0]) is not { } i) continue;
                if (row.Values.GetValueOrDefault(Value) is { } v) values[i] = v;
                if (row.Values.GetValueOrDefault(Impact) is { } m) impacts[i] = m;
            }
            if (values.Count == 0) continue;
            string? group = spec.By is null ? null : g.Key;
            DateTimeOffset[] buckets = [.. values.Keys.Where(i => ConditionRule.Watched(spec, i)).Order().Select(i => ConditionRule.StartOf(spec.Bucket, i))];
            watched[g.Key] = new RuleWatched(ConditionRule.StartOf(spec.Bucket, values.Keys.Min()), ConditionRule.StartOf(spec.Bucket, values.Keys.Max() + 1), buckets);
            foreach (ConditionCase c in ConditionRule.Evaluate(spec, values))
            {
                DateTimeOffset start = ConditionRule.StartOf(spec.Bucket, c.First), end = ConditionRule.StartOf(spec.Bucket, c.Last + 1);
                (double? sum, double? before) = impact is null ? (null, null) : Sums(spec, c, impacts, impact.LastYear);
                cases.Add(new RuleCase(start, (long)(end - start).TotalMilliseconds, c.Open ? RuleOutcomes.Open : RuleOutcomes.Completed,
                    group, spec.By == "@source" ? group : null, null, sum, before, c.Buckets, c.Missing, c.Worst,
                    new Dictionary<string, string?> { ["average"] = c.Mean.ToString("R", CultureInfo.InvariantCulture) }));
            }
        }
        return new ConditionAnswer(cases, watched);
    }

    /// <summary>The impact over the case's buckets, and over the same dates a year before when every one of them has data.</summary>
    private static (double? Sum, double? Before) Sums(ConditionSpec spec, ConditionCase c, Dictionary<long, double> impacts, bool lastYear)
    {
        double sum = 0, before = 0;
        bool any = false, full = lastYear;
        for (long i = c.First; i <= c.Last; i++)
        {
            if (!ConditionRule.Watched(spec, i) || !impacts.TryGetValue(i, out double v)) continue;
            any = true;
            sum += v;
            if (full && impacts.TryGetValue(ConditionRule.YearBefore(spec.Bucket, i), out double y)) before += y;
            else full = false;
        }
        return (any ? sum : null, any && full ? before : null);
    }
}
