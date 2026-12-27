// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json.Nodes;
using Fbmcp.Api.Core.Configs;
using Fbmcp.Api.Core.Query;
using Fbmcp.Api.Core.Search;
using Fbmcp.Api.Core.Segments;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.Core.Rules;

/// <summary>What a rule's section asks for: its cases in a range, of one group or of one value of a captured field.</summary>
internal sealed record RuleResultFilter(
    DateTimeOffset? From, DateTimeOffset? To, string? Terminal, IReadOnlyList<QueryFilter> Where, int MaxItems = 200, int MaxGroups = 50);

/// <summary>
/// A rule's results in one answer: cases, groups, change over time and impact, the same for event
/// rules (read from their stored rows) and condition rules (evaluated on the stored data).
/// </summary>
internal sealed class RuleResults(FbmcpDbContext db, SegmentQuery segments, ConditionCases conditions, Datasets datasets)
{
    /// <summary>How far before the range a case may start and still reach into it.</summary>
    private static readonly TimeSpan Reach = TimeSpan.FromDays(31);

    public async Task<RuleResult> LoadAsync(RuleInfo rule, RuleResultFilter f, CancellationToken ct)
    {
        (IEnumerable<RuleCase> cases, IReadOnlyDictionary<string, RuleWatched> watched) = rule.Condition is not null
            ? await OfConditionAsync(rule, ct)
            : await OfEventsAsync(rule, f, ct);
        if (f.Terminal is { } t) cases = cases.Where(c => c.Terminal == t || (rule.Condition is { By: "@source" } && c.Group == t));
        foreach (QueryFilter w in f.Where)
        {
            cases = cases.Where(c => Passes(w, ValueOf(rule, c, w.Field)));
            if (w.Field == GroupField(rule))
                watched = watched.Where(x => Passes(w, x.Key)).ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
        }
        if (f.Terminal is { } only && GroupField(rule) == "@source")
            watched = watched.Where(x => x.Key == only).ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
        return RuleResultMath.Build(cases, rule.Display, watched, f.From, f.To, f.MaxItems, f.MaxGroups);
    }

    /// <summary>The fields a rule's results can be filtered by: what it is split by, and what it captures.</summary>
    public static IReadOnlyList<string> FilterFields(RuleInfo rule) => rule.Condition is { } c
        ? c.By is null ? [] : [c.By]
        : ["@source", .. rule.Captures.Select(x => x.Name)];

    private static string? GroupField(RuleInfo rule) =>
        rule.Condition is { } c ? c.By : rule.Display.SplitBy == "terminal" ? "@source" : rule.Display.SplitBy;

    private static string? ValueOf(RuleInfo rule, RuleCase c, string field) =>
        field == GroupField(rule) ? c.Group : field == "@source" ? c.Terminal : c.Values.GetValueOrDefault(field);

    private static bool Passes(QueryFilter f, string? value) => f.Op == "range"
        ? Number(value) is { } n && (f.Min is not { } lo || n >= lo) && (f.Max is not { } hi || n <= hi)
        : PostgresFc2QueryEngine.MatchesStringFilter(f, value);

    private async Task<(IEnumerable<RuleCase>, IReadOnlyDictionary<string, RuleWatched>)> OfConditionAsync(RuleInfo rule, CancellationToken ct)
    {
        ConditionAnswer a = await conditions.LoadAsync(rule.Workflow, rule.Condition!, rule.Display.Impact, rule.Config, ct);
        return (a.Cases, a.Watched);
    }

    private async Task<(IEnumerable<RuleCase>, IReadOnlyDictionary<string, RuleWatched>)> OfEventsAsync(RuleInfo rule, RuleResultFilter f, CancellationToken ct)
    {
        HashSet<string> personal = (await datasets.PersonalAsync([rule.Workflow], ct)).GetValueOrDefault(rule.Workflow) ?? [];
        string[] captures = [.. rule.Captures.Where(c => !personal.Contains(c.Attr)).Select(c => c.Name)];
        string? split = rule.Display.SplitBy;
        RuleImpact? impact = rule.Display.Impact;
        HashSet<string> needed = new([.. captures, "outcome", "duration_ms", "open_ms"], StringComparer.Ordinal);

        var cases = new List<RuleCase>();
        CompiledFilter cf = await segments.CompileAsync(new RowFilter
        {
            Workflow = rule.Workflow,
            Rule = rule.Name,
            Terminal = f.Terminal,
            From = f.From - Reach,
            To = f.To,
        }, ct);
        await segments.ScanProjectedAsync(cf, null, _ => true, s => PostgresFc2QueryEngine.NeededIndices(s.Attrs, needed),
            needTime: true, needMeta: false, needRaw: true, decodeTextForNumeric: true, (s, d) =>
            {
                if (d is null) return true;
                string terminal = segments.Catalog.Source(s.SourceKey)?.Terminal ?? "";
                int outcome = d.AttrIndex("outcome"), duration = d.AttrIndex("duration_ms"), open = d.AttrIndex("open_ms");
                (string Name, int At)[] columns = [.. captures.Select(c => (c, d.AttrIndex(c)))];
                var mine = new List<RuleCase>();
                for (int i = 0; i < d.Count; i++)
                {
                    if (!d.HasTime(i) || !cf.InTime(d, i) || Text(d, outcome, i) is not { } result) continue;
                    var values = columns.ToDictionary(c => c.Name, c => Text(d, c.At, i), StringComparer.Ordinal);
                    (double? value, double? from) = Impact(impact, values);
                    double? ms = Double(d, duration, i) ?? Double(d, open, i);
                    mine.Add(new RuleCase(DateTimeOffset.UnixEpoch.AddTicks(d.Ts(i) / 100), ms is { } m ? (long)m : null, result,
                        split is null ? null : split == "terminal" ? terminal : values.GetValueOrDefault(split), terminal, s.RowId(i),
                        value, from, null, 0, null, values));
                }
                lock (cases) cases.AddRange(mine);
                return true;
            }, ct);
        return (cases, split == "terminal" ? await WatchedAsync(rule.Workflow, f.Terminal, ct) : new Dictionary<string, RuleWatched>());
    }

    /// <summary>Each terminal's first and last flow, of any of the workflow's rules: the time its logs cover.</summary>
    private async Task<Dictionary<string, RuleWatched>> WatchedAsync(string workflow, string? terminal, CancellationToken ct)
    {
        var rows = await db.RunRuleSummaries.AsNoTracking()
            .Where(s => s.Workflow == workflow && (terminal == null || s.Terminal == terminal) && s.FirstTs != null && s.LastTs != null)
            .GroupBy(s => s.Terminal)
            .Select(g => new { Terminal = g.Key, First = g.Min(s => s.FirstTs), Last = g.Max(s => s.LastTs) })
            .ToListAsync(ct);
        return rows.ToDictionary(r => r.Terminal, r => new RuleWatched(r.First!.Value, r.Last!.Value), StringComparer.Ordinal);
    }

    private static (double? Value, double? From) Impact(RuleImpact? impact, Dictionary<string, string?> values)
    {
        if (impact is null || Number(values.GetValueOrDefault(impact.Field)) is not { } value) return (null, null);
        if (!impact.Change) return (value, null);
        return impact.From is { } f && Number(values.GetValueOrDefault(f)) is { } from ? (value - from, from) : (null, null);
    }

    private static double? Number(string? s) =>
        double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v) && double.IsFinite(v) ? v : null;

    private static double? Double(SegmentData d, int a, int i) => a >= 0 ? Number(Text(d, a, i)) : null;

    private static string? Text(SegmentData d, int a, int i) =>
        a < 0 || d.AttrTag(a, i) == SegmentFormat.TagNull ? null : Encoding.UTF8.GetString(d.AttrBytes(a, i));
}
