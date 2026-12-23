// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fbmcp.Api.Core.Search;
using Fbmcp.Api.Core.Segments;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.Core.Rules;

/// <summary>One step of a rule, as configured.</summary>
internal sealed record RuleStepInfo(string Name, string Mode);

/// <summary>
/// A rule of a workflow. <see cref="InConfig"/> is false for a rule that has results but is no longer in the
/// workflow's latest revision; its kind and steps are then unknown.
/// </summary>
internal sealed record RuleInfo(
    string Workflow, string Name, string? Kind, string? Description, string? Within,
    IReadOnlyList<RuleStepInfo> Steps, bool InConfig, bool HasResults)
{
    public RuleDisplay Display { get; init; } = RuleDisplay.Default(Name);

    /// <summary>Set for a condition rule, which fbmcp-c evaluates on the stored rows; null for an event rule.</summary>
    public ConditionSpec? Condition { get; init; }

    /// <summary>The columns an event rule copies from its lines, and the attribute each comes from.</summary>
    public IReadOnlyList<RuleCaptureInfo> Captures { get; init; } = [];

    /// <summary>The rule as configured, as JSON.</summary>
    public string Config { get; init; } = "";

    public bool WritesRows { get; init; } = true;
}

internal sealed record RuleCaptureInfo(string Name, string Attr);

/// <summary>Filters for rule totals and charts. Times are event times (the instances' first step).</summary>
internal sealed record RuleFilter(
    string? Workflow, string? Rule, string? RunId, string? Terminal, string? Outcome, DateTimeOffset? From, DateTimeOffset? To);

/// <summary>Duration statistics, in whole milliseconds, over the instances that have a duration.</summary>
internal sealed record RuleDurations(long Count, long? Min, double? Avg, long? Max, long? P50, long? P95, long? P99)
{
    public static readonly RuleDurations None = new(0, null, null, null, null, null, null);
}

/// <summary>Rule instances of one group (rule, and day, terminal and outcome when split by them).</summary>
internal sealed record RuleTotal(
    string Rule, DateOnly? Day, string? Terminal, string? Outcome, long Count, int Runs, RuleDurations Durations,
    DateTimeOffset? FirstTs, DateTimeOffset? LastTs, string? Workflow = null)
{
    /// <summary>What the rule's display says of the outcome; null when it was not looked up.</summary>
    public bool? Bad { get; init; }

    /// <summary>Whether these cases are a problem: the rule's own wording decides, else failed and timeout.</summary>
    public bool IsBad => Bad ?? Outcome is RuleOutcomes.Failed or RuleOutcomes.Timeout;

    /// <summary>How long the cases with a known length lasted together.</summary>
    public long TotalMs => (long)((Durations.Avg ?? 0) * Durations.Count);
}

/// <summary>Duration statistics per time bucket; bucket <c>i</c> covers [Start + i × BucketSeconds, …).</summary>
internal sealed record RuleDurationSeries(DateTimeOffset Start, long BucketSeconds, int Buckets, IReadOnlyList<RuleDurations> Points);

/// <summary>What a rule histogram splits its counts by.</summary>
internal enum RuleSplit
{
    None,
    Outcome,
    Terminal,
}

/// <summary>
/// The rules of a workflow, their totals and their charts (docs/features/rules.md). Totals read the per-run rule
/// summaries; charts read <c>rule_rollup_1m</c>, so their buckets are whole minutes. Percentiles come from the merged
/// duration sketches: they are within 1% and kept inside the exact minimum and maximum.
/// </summary>
internal sealed class RuleQueries(FbmcpDbContext db, ConditionCases conditions)
{
    public const int MaxBuckets = 2000;
    public const int MaxSeries = 20;

    /// <summary>The rules of one workflow, or of every workflow, from the latest revision, plus rules with results.</summary>
    public async Task<IReadOnlyList<RuleInfo>> ListAsync(string? workflow, CancellationToken ct)
    {
        List<WorkflowRevision> revisions = await db.WorkflowRevisions.AsNoTracking()
            .Join(db.Workflows.AsNoTracking(), r => new { Id = r.WorkflowId, Rev = r.Revision }, w => new { w.Id, Rev = w.LatestRevision }, (r, w) => r)
            .Where(r => workflow == null || r.WorkflowId == workflow)
            .ToListAsync(ct);
        List<WorkflowRule> withResults = await db.Database.SqlQuery<WorkflowRule>($"""
            SELECT DISTINCT workflow AS "Workflow", rule AS "Rule" FROM run_rule_summaries
            WHERE ({workflow}::text IS NULL OR workflow = {workflow}::text)
            UNION
            SELECT DISTINCT workflow, rule FROM rule_rollup_1m
            WHERE ({workflow}::text IS NULL OR workflow = {workflow}::text)
            """).ToListAsync(ct);
        var results = withResults.Select(r => (r.Workflow, r.Rule)).ToHashSet();

        var list = new List<RuleInfo>();
        foreach (WorkflowRevision rev in revisions.OrderBy(r => r.WorkflowId, StringComparer.Ordinal))
        {
            foreach (RuleInfo info in FromConfig(rev.WorkflowId, rev.Config))
            {
                bool found = results.Remove((info.Workflow, info.Name));
                list.Add(info with { HasResults = found || info.Condition is not null });
            }
        }
        list.AddRange(results.OrderBy(r => r.Rule, StringComparer.Ordinal)
            .Select(r => new RuleInfo(r.Workflow, r.Rule, null, null, null, [], InConfig: false, HasResults: true)));
        // Per workflow: the configured rules in config order, then the rules that only have results (a stable sort).
        return [.. list.OrderBy(r => r.Workflow, StringComparer.Ordinal).ThenBy(r => !r.InConfig)];
    }

    /// <summary>The rules section of a workflow config (fbmcp-w's docs/features/rules.md), with its defaults.</summary>
    internal static IEnumerable<RuleInfo> FromConfig(string workflow, string config)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(config);
        }
        catch (JsonException)
        {
            yield break;
        }
        foreach (JsonNode? c in root?["rules"]?["conditions"] as JsonArray ?? [])
        {
            if (ConditionSpec.Read(c) is not { } spec) continue;
            string? about = Text(c!["description"]);
            yield return new RuleInfo(workflow, spec.Name, "condition", about, null, [], InConfig: true, HasResults: true)
            {
                Condition = spec, Config = c.ToJsonString(),
                Display = RuleDisplay.Read(c["display"], spec.Name, about, isCondition: true, spec.By),
            };
        }
        if (root?["rules"]?["entries"] is not JsonArray entries) yield break;
        foreach (JsonNode? e in entries)
        {
            if (e is not JsonObject o || Text(o["name"]) is not { } name || !RuleNames.IsValid(name)) continue;
            var steps = new List<RuleStepInfo>();
            if (o["steps"] is JsonArray a)
            {
                for (int i = 0; i < a.Count; i++)
                {
                    steps.Add(new RuleStepInfo(
                        Text(a[i]?["name"]) ?? "step" + (i + 1).ToString(CultureInfo.InvariantCulture),
                        Text(a[i]?["mode"]) ?? "required"));
                }
            }
            yield return new RuleInfo(workflow, name, Text(o["kind"]) ?? "sequence", Text(o["description"]), Text(o["within"]),
                steps, InConfig: true, HasResults: false)
            {
                Display = RuleDisplay.Read(o["display"], name, Text(o["description"]), isCondition: false, null, Text(o["kind"]) ?? "sequence"),
                Captures = [.. (o["capture"] as JsonArray ?? []).OfType<JsonObject>().Select(c => new RuleCaptureInfo(
                    Text(c["as"]) is { Length: > 0 } a2 ? a2 : Text(c["step"]) + "_" + Text(c["attr"]), Text(c["attr"]) ?? ""))],
                Config = o.ToJsonString(),
                WritesRows = !(o["rows"] is JsonValue rows && rows.TryGetValue(out bool on) && !on),
            };
        }
    }

    /// <summary>One rule of a workflow, or null when it is not configured and has no results.</summary>
    public async Task<RuleInfo?> FindAsync(string workflow, string rule, CancellationToken ct) =>
        (await ListAsync(workflow, ct)).FirstOrDefault(r => r.Workflow == workflow && r.Name == rule);

    /// <summary>The configured rules by workflow and name, read once per request.</summary>
    private async Task<Dictionary<(string Workflow, string Name), RuleInfo>> ConfiguredAsync(CancellationToken ct) =>
        _configured ??= (await db.WorkflowRevisions.AsNoTracking()
            .Join(db.Workflows.AsNoTracking(), r => new { Id = r.WorkflowId, Rev = r.Revision }, w => new { w.Id, Rev = w.LatestRevision }, (r, w) => r)
            .ToListAsync(ct))
            .SelectMany(r => FromConfig(r.WorkflowId, r.Config))
            .GroupBy(r => (r.Workflow, r.Name)).ToDictionary(g => g.Key, g => g.First());

    private Dictionary<(string Workflow, string Name), RuleInfo>? _configured;

    /// <summary>
    /// Condition rules in the shape of the event rules' totals. A case counts in every range it touches; with
    /// <paramref name="byDay"/> it counts on the day it starts.
    /// </summary>
    private async Task<IEnumerable<RuleTotal>> ConditionTotalsAsync(
        IEnumerable<RuleInfo> rules, RuleFilter f, bool byDay, bool byTerminal, bool byOutcome, bool byWorkflow, CancellationToken ct)
    {
        var totals = new List<RuleTotal>();
        foreach (RuleInfo rule in rules)
        {
            ConditionAnswer a;
            try
            {
                a = await conditions.LoadAsync(rule.Workflow, rule.Condition!, rule.Display.Impact, rule.Config, ct);
            }
            catch (Query.QueryRefusedException)
            {
                // Its own section says what is wrong with it; the other rules' totals must not fail with it.
                continue;
            }
            totals.AddRange(a.Cases
                .Where(c => (f.From is not { } x || c.End > x) && (f.To is not { } y || c.Start < y)
                    && (f.Terminal is null || c.Terminal == f.Terminal) && (f.Outcome is null || c.Outcome == f.Outcome))
                .GroupBy(c => (Day: byDay ? DateOnly.FromDateTime(c.Start.UtcDateTime) : (DateOnly?)null,
                    Terminal: byTerminal ? c.Terminal : null, Outcome: byOutcome ? c.Outcome : null))
                .OrderBy(g => g.Key.Day).ThenBy(g => g.Key.Terminal, StringComparer.Ordinal).ThenBy(g => g.Key.Outcome, StringComparer.Ordinal)
                .Select(g =>
                {
                    long[] ms = [.. g.Select(c => RuleResultMath.Overlap(c.Start, c.End, f.From, f.To)).Order()];
                    var sketch = new RuleSketch();
                    foreach (long v in ms) sketch.Add(v);
                    var durations = new RuleDurations(ms.Length, ms[0], ms.Average(), ms[^1],
                        sketch.Percentile(0.50, ms[0], ms[^1]), sketch.Percentile(0.95, ms[0], ms[^1]), sketch.Percentile(0.99, ms[0], ms[^1]));
                    return new RuleTotal(rule.Name, g.Key.Day, g.Key.Terminal, g.Key.Outcome, ms.Length, 0, durations,
                        g.Min(c => c.Start), g.Max(c => c.Start), byWorkflow ? rule.Workflow : null);
                }));
        }
        return totals;
    }

    private static string? Text(JsonNode? n) =>
        n is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    /// <summary>
    /// Instances per rule, and per day, terminal and outcome when asked, from the rule summaries. A summary row is in
    /// the range when its instances' starts (first_ts to last_ts) overlap it.
    /// </summary>
    public async Task<IReadOnlyList<RuleTotal>> TotalsAsync(RuleFilter f, bool byDay, bool byTerminal, bool byOutcome, CancellationToken ct, bool byWorkflow = false)
    {
        DateTimeOffset? from = f.From?.ToUniversalTime(), to = f.To?.ToUniversalTime();
        List<TotalRow> rows = await db.Database.SqlQuery<TotalRow>($$"""
            SELECT
                s.rule AS "Rule",
                CASE WHEN {{byWorkflow}} THEN s.workflow END AS "Workflow",
                CASE WHEN {{byDay}} THEN s.day END AS "Day",
                CASE WHEN {{byTerminal}} THEN s.terminal END AS "Terminal",
                CASE WHEN {{byOutcome}} THEN s.outcome END AS "Outcome",
                sum(s.count)::bigint AS "Count",
                count(DISTINCT s.run_id)::int AS "Runs",
                sum(s.dur_count)::bigint AS "DurCount",
                sum(s.dur_sum_ms)::bigint AS "DurSum",
                min(s.dur_min_ms) AS "DurMin",
                max(s.dur_max_ms) AS "DurMax",
                (jsonb_agg(s.sketch) FILTER (WHERE s.sketch IS NOT NULL))::text AS "Sketches",
                min(s.first_ts) AS "FirstTs", max(s.last_ts) AS "LastTs"
            FROM run_rule_summaries s
            WHERE ({{f.Workflow}}::text IS NULL OR s.workflow = {{f.Workflow}}::text)
              AND ({{f.Rule}}::text IS NULL OR s.rule = {{f.Rule}}::text)
              AND ({{f.RunId}}::text IS NULL OR s.run_id = {{f.RunId}}::text)
              AND ({{f.Terminal}}::text IS NULL OR s.terminal = {{f.Terminal}}::text)
              AND ({{f.Outcome}}::text IS NULL OR s.outcome = {{f.Outcome}}::text)
              AND ({{from}}::timestamptz IS NULL OR coalesce(s.last_ts, s.received_at) >= {{from}}::timestamptz)
              AND ({{to}}::timestamptz IS NULL OR coalesce(s.first_ts, s.received_at) < {{to}}::timestamptz)
            GROUP BY 1, 2, 3, 4, 5
            ORDER BY 2 NULLS FIRST, 1, 3 NULLS FIRST, 4 NULLS FIRST, 5 NULLS FIRST
            """).ToListAsync(ct);
        IEnumerable<RuleTotal> totals = rows.Select(r => new RuleTotal(r.Rule, ParseDay(r.Day), r.Terminal, r.Outcome, r.Count, r.Runs,
            Durations(r.DurCount, r.DurSum, r.DurMin, r.DurMax, r.Sketches), r.FirstTs, r.LastTs, r.Workflow));
        Dictionary<(string Workflow, string Name), RuleInfo> configured = await ConfiguredAsync(ct);
        RuleInfo[] mine = [.. configured.Values.Where(r => (f.Workflow is null || r.Workflow == f.Workflow) && (f.Rule is null || r.Name == f.Rule))];
        // Condition rules belong to the stored data, not to one run.
        if (f.RunId is null)
            totals = totals.Concat(await ConditionTotalsAsync(mine.Where(r => r.Condition is not null), f, byDay, byTerminal, byOutcome, byWorkflow, ct));
        if (!byOutcome) return [.. totals];
        ILookup<string, RuleInfo> named = mine.ToLookup(r => r.Name, StringComparer.Ordinal);
        RuleDisplay? Of(RuleTotal t) => (t.Workflow is { } w ? configured.GetValueOrDefault((w, t.Rule)) : named[t.Rule].FirstOrDefault())?.Display;
        return [.. totals.Where(t => Of(t)?.IsHidden(t.Outcome) != true).Select(t => t with { Bad = Of(t)?.IsBad(t.Outcome) })];
    }

    /// <summary>
    /// Instances per time bucket of their first step, split by outcome or terminal. Buckets are at least a minute
    /// wide; a range edge inside a minute takes that whole minute.
    /// </summary>
    public async Task<RowHistogram> HistogramAsync(RuleFilter f, int buckets, RuleSplit split, int maxSeries, CancellationToken ct)
    {
        (long startMin, long widthMin, int n, long fromMin, long toMin) = Grid(f, buckets);
        string? splitKey = split switch { RuleSplit.Outcome => "outcome", RuleSplit.Terminal => "terminal", _ => null };
        List<BucketCount> rows = await db.Database.SqlQuery<BucketCount>($$"""
            SELECT
                ((r.minute - {{startMin}}) / {{widthMin}})::int AS "Bucket",
                CASE {{splitKey}}::text WHEN 'outcome' THEN r.outcome WHEN 'terminal' THEN s.terminal END AS "Key",
                sum(r.n)::bigint AS "Count"
            FROM rule_rollup_1m r
            LEFT JOIN sources s ON s.source_key = r.source_key
            WHERE r.minute >= {{fromMin}} AND r.minute < {{toMin}}
              AND ({{f.Workflow}}::text IS NULL OR r.workflow = {{f.Workflow}}::text)
              AND ({{f.Rule}}::text IS NULL OR r.rule = {{f.Rule}}::text)
              AND ({{f.RunId}}::text IS NULL OR r.run_id = {{f.RunId}}::text)
              AND ({{f.Terminal}}::text IS NULL OR s.terminal = {{f.Terminal}}::text)
              AND ({{f.Outcome}}::text IS NULL OR r.outcome = {{f.Outcome}}::text)
            GROUP BY 1, 2
            """).ToListAsync(ct);

        var counts = new Dictionary<string, long[]>(StringComparer.Ordinal);
        foreach (BucketCount r in rows)
        {
            if (r.Bucket < 0 || r.Bucket >= n) continue;
            string key = r.Key ?? "";
            if (!counts.TryGetValue(key, out long[]? c)) counts[key] = c = new long[n];
            c[r.Bucket] += r.Count;
        }
        var ordered = counts.Select(e => new HistogramSeries(splitKey is null ? null : e.Key, e.Value.Sum(), e.Value))
            .OrderByDescending(s => s.Total).ThenBy(s => s.Key, StringComparer.Ordinal).ToList();
        var series = ordered.Take(maxSeries).ToList();
        if (ordered.Count > maxSeries)
        {
            long[] other = new long[n];
            foreach (HistogramSeries s in ordered.Skip(maxSeries))
            {
                for (int i = 0; i < n; i++) other[i] += s.Counts[i];
            }
            series.Add(new HistogramSeries(null, other.Sum(), other));
        }
        return new RowHistogram(DateTimeOffset.FromUnixTimeSeconds(startMin * 60), widthMin * 60, n, series.Sum(s => s.Total), series);
    }

    /// <summary>Duration statistics per time bucket of the instances' first step, from the merged sketches.</summary>
    public async Task<RuleDurationSeries> DurationsAsync(RuleFilter f, int buckets, CancellationToken ct)
    {
        (long startMin, long widthMin, int n, long fromMin, long toMin) = Grid(f, buckets);
        List<DurationRow> rows = await db.Database.SqlQuery<DurationRow>($$"""
            SELECT
                ((r.minute - {{startMin}}) / {{widthMin}})::int AS "Bucket",
                sum(r.dur_n)::bigint AS "DurCount",
                sum(r.dur_sum)::bigint AS "DurSum",
                min(r.dur_min) AS "DurMin",
                max(r.dur_max) AS "DurMax",
                (jsonb_agg(r.sketch) FILTER (WHERE r.sketch IS NOT NULL))::text AS "Sketches"
            FROM rule_rollup_1m r
            LEFT JOIN sources s ON s.source_key = r.source_key
            WHERE r.minute >= {{fromMin}} AND r.minute < {{toMin}} AND r.dur_n > 0
              AND ({{f.Workflow}}::text IS NULL OR r.workflow = {{f.Workflow}}::text)
              AND ({{f.Rule}}::text IS NULL OR r.rule = {{f.Rule}}::text)
              AND ({{f.RunId}}::text IS NULL OR r.run_id = {{f.RunId}}::text)
              AND ({{f.Terminal}}::text IS NULL OR s.terminal = {{f.Terminal}}::text)
              AND ({{f.Outcome}}::text IS NULL OR r.outcome = {{f.Outcome}}::text)
            GROUP BY 1
            """).ToListAsync(ct);
        var points = Enumerable.Repeat(RuleDurations.None, n).ToArray();
        foreach (DurationRow r in rows)
        {
            if (r.Bucket < 0 || r.Bucket >= n) continue;
            points[r.Bucket] = Durations(r.DurCount, r.DurSum, r.DurMin, r.DurMax, r.Sketches);
        }
        return new RuleDurationSeries(DateTimeOffset.FromUnixTimeSeconds(startMin * 60), widthMin * 60, n, points);
    }

    /// <summary>
    /// The bucket grid in minutes: the width is the histogram ladder's (<see cref="RowHistogramService.WidthFor"/>), at
    /// least a minute, aligned to the Unix epoch. The minutes read are those touching [From, To).
    /// </summary>
    private static (long StartMin, long WidthMin, int N, long FromMin, long ToMin) Grid(RuleFilter f, int buckets)
    {
        DateTimeOffset from = f.From?.ToUniversalTime() ?? throw new ArgumentException("From is required.", nameof(f));
        DateTimeOffset to = f.To?.ToUniversalTime() ?? throw new ArgumentException("To is required.", nameof(f));
        long widthMin = Math.Max(1, RowHistogramService.WidthFor(to - from, buckets) / 60);
        long fromMin = SegmentFormat.FloorDiv(from.ToUnixTimeSeconds(), 60);
        long toMin = SegmentFormat.FloorDiv(to.ToUnixTimeSeconds() + 59, 60);
        long startMin = SegmentFormat.FloorDiv(fromMin, widthMin) * widthMin;
        int n = (int)Math.Max(1, (toMin - startMin + widthMin - 1) / widthMin);
        return (startMin, widthMin, n, fromMin, toMin);
    }

    /// <summary>Durations from added-up counters and a JSON array of sketches to merge.</summary>
    internal static RuleDurations Durations(long count, long sum, long? min, long? max, string? sketches)
    {
        if (count <= 0 || min is not { } lo || max is not { } hi) return RuleDurations.None;
        var merged = new RuleSketch();
        if (sketches is not null && JsonNode.Parse(sketches) is JsonArray a)
        {
            foreach (JsonNode? s in a)
            {
                if (RuleSketch.Parse(s) is { } sk) merged.Merge(sk);
            }
        }
        return new RuleDurations(count, lo, (double)sum / count, hi,
            merged.Percentile(0.50, lo, hi), merged.Percentile(0.95, lo, hi), merged.Percentile(0.99, lo, hi));
    }

    private static DateOnly? ParseDay(string? day) =>
        DateOnly.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly d) ? d : null;

    private sealed record WorkflowRule(string Workflow, string Rule);

    private sealed record TotalRow(
        string Rule, string? Workflow, string? Day, string? Terminal, string? Outcome, long Count, int Runs, long DurCount, long DurSum,
        long? DurMin, long? DurMax, string? Sketches, DateTimeOffset? FirstTs, DateTimeOffset? LastTs);

    private sealed record BucketCount(int Bucket, string? Key, long Count);

    private sealed record DurationRow(int Bucket, long DurCount, long DurSum, long? DurMin, long? DurMax, string? Sketches);
}
