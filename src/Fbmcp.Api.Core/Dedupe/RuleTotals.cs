// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text;
using Fbmcp.Api.Core.Rules;
using Fbmcp.Api.Core.Segments;
using Fbmcp.Api.Data;

namespace Fbmcp.Api.Core.Dedupe;

/// <summary>
/// A dedupe workflow's rule numbers, computed by fbmcp-c from the flow instances it keeps (one rule row each), as
/// fbmcp-w computes them while it reads: per rule, outcome, terminal and UTC day of
/// the first step, the instances and, over those with a duration, its count, sum, min, max and sketch.
/// </summary>
internal sealed class RuleTotals(DateTimeOffset now)
{
    private readonly Dictionary<(string RunId, string Rule, string Outcome, string Terminal, string Day), Acc> _groups = [];
    private readonly Dictionary<string, StoredSegment> _headers = new(StringComparer.Ordinal);

    public void Add(StoredSegment s)
    {
        _headers.TryAdd(s.RunId, s);
        SegmentData d = s.Data;
        int outcome = d.AttrIndex("outcome"), duration = d.AttrIndex("duration_ms");
        for (int i = 0; i < d.Count; i++)
        {
            if (!d.HasTime(i)) continue; // fbmcp-w never starts an instance on a line without a time.
            long ts = d.Ts(i);
            string day = SegmentFormat.DateOf(SegmentFormat.DayOf(ts)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var key = (s.RunId, s.Rule, Text(d, outcome, i), s.Terminal, day);
            if (!_groups.TryGetValue(key, out Acc? acc))
            {
                acc = new Acc();
                _groups[key] = acc;
            }
            acc.Add(ts, Duration(d, duration, i));
        }
    }

    public IEnumerable<RunRuleSummary> Summaries(string workflow)
    {
        foreach (((string runId, string rule, string outcome, string terminal, string day), Acc a) in _groups)
        {
            StoredSegment h = _headers[runId];
            yield return new RunRuleSummary
            {
                RunId = runId,
                Rule = rule,
                Outcome = outcome,
                Terminal = terminal,
                Day = day,
                Workflow = workflow,
                WorkflowRevision = h.Revision,
                ConfigHash = h.ConfigHash,
                Instance = h.Instance,
                CycleId = h.CycleId,
                Count = a.Count,
                DurCount = a.DurCount,
                DurSumMs = a.DurSum,
                DurMinMs = a.DurCount > 0 ? a.DurMin : null,
                DurMaxMs = a.DurCount > 0 ? a.DurMax : null,
                Sketch = a.DurCount > 0 ? a.Sketch.ToJson() : null,
                FirstTs = At(a.First),
                LastTs = At(a.Last),
                Source = SummarySources.Result,
                ReceivedAt = now,
            };
        }
    }

    /// <summary>A rule segment's instances per minute and outcome, for <c>rule_rollup_1m</c>.</summary>
    public static RuleStat[] StatsOf(SegmentMeta m)
    {
        SegmentData d = SegmentData.Decode(m.Data, m.Attrs);
        int outcome = d.AttrIndex("outcome"), duration = d.AttrIndex("duration_ms");
        var groups = new Dictionary<(long Minute, string Outcome), Acc>();
        for (int i = 0; i < d.Count; i++)
        {
            if (!d.HasTime(i)) continue;
            var key = (SegmentFormat.MinuteOf(d.Ts(i)), Text(d, outcome, i));
            if (!groups.TryGetValue(key, out Acc? acc))
            {
                acc = new Acc();
                groups[key] = acc;
            }
            acc.Add(d.Ts(i), Duration(d, duration, i));
        }
        return [.. groups.OrderBy(g => g.Key.Minute).ThenBy(g => g.Key.Outcome, StringComparer.Ordinal).Select(g => new RuleStat(
            g.Key.Minute, g.Key.Outcome, (int)g.Value.Count, (int)g.Value.DurCount, g.Value.DurSum,
            g.Value.DurCount > 0 ? g.Value.DurMin : 0, g.Value.DurCount > 0 ? g.Value.DurMax : 0,
            [.. g.Value.Sketch.Buckets.Select(b => (b.Key, b.Value))]))];
    }

    private static DateTimeOffset? At(long? ns) => ns is { } v ? DateTimeOffset.UnixEpoch.AddTicks(v / 100) : null;

    private static string Text(SegmentData d, int a, int i) =>
        a < 0 || d.AttrTag(a, i) == SegmentFormat.TagNull ? "" : Encoding.UTF8.GetString(d.AttrBytes(a, i));

    private static long? Duration(SegmentData d, int a, int i) =>
        a >= 0 && d.TryGetDouble(a, i, out double ms) && double.IsFinite(ms) && ms >= 0 ? (long)ms : null;

    private sealed class Acc
    {
        public long Count;
        public long DurCount;
        public long DurSum;
        public long DurMin;
        public long DurMax;
        public long? First;
        public long? Last;
        public readonly RuleSketch Sketch = new();

        public void Add(long ts, long? durationMs)
        {
            Count++;
            First = First is { } f ? Math.Min(f, ts) : ts;
            Last = Last is { } l ? Math.Max(l, ts) : ts;
            if (durationMs is not { } ms) return;
            DurMin = DurCount == 0 ? ms : Math.Min(DurMin, ms);
            DurMax = DurCount == 0 ? ms : Math.Max(DurMax, ms);
            DurCount++;
            DurSum += ms;
            Sketch.Add(ms);
        }
    }
}
