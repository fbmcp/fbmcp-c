// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Api.Core.Rules;
using Fbmcp.Api.Core.Search;
using Fbmcp.Api.Core.Settings;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;
using static Fbmcp.Api.Core.Reports.ReportMath;
using static System.FormattableString;

namespace Fbmcp.Api.Core.Reports;

/// <summary>
/// Builds a date-range report (docs/features/reports.md) from the pre-counted tables only: summaries, category counts
/// and rule summaries. It never reads rows, so a year costs about as much as a day.
/// </summary>
internal sealed class ReportService(FbmcpDbContext db, ReportQueries groups, CategoryQueries categories, RuleQueries rules, DetectionSettingsService settings)
{
    private const int MaxWithoutSummaries = 50;
    private const int MaxSpikesPerWorkflow = 20;
    private const int CategorySeries = 8;

    public async Task<Report> BuildAsync(ReportRequest r, CancellationToken ct)
    {
        string wf = string.Join(',', r.Workflows);
        (DateTimeOffset from, DateTimeOffset to) = Instants(r.From, r.To);
        (DateTimeOffset prevFrom, DateTimeOffset prevTo) = Instants(r.CompareFrom, r.CompareTo);
        int days = Days(r.From, r.To);

        Dictionary<string, Workflow> workflows = await db.Workflows.AsNoTracking()
            .Where(w => r.Workflows.Contains(w.Id)).ToDictionaryAsync(w => w.Id, StringComparer.Ordinal, ct);

        Task<IReadOnlyList<ReportGroup>> G(DateTimeOffset f, DateTimeOffset t, bool byWorkflow, bool byTerminal, string? period) =>
            groups.GroupsAsync(wf, f, t, byWorkflow, byTerminal, period, ct);

        // One DbContext, so one query at a time.
        ReportGroup? setNow = (await G(from, to, false, false, null)) is [var n, ..] ? n : null;
        ReportGroup? setPrev = (await G(prevFrom, prevTo, false, false, null)) is [var p, ..] ? p : null;
        IReadOnlyList<ReportGroup> wfNow = await G(from, to, true, false, null);
        IReadOnlyList<ReportGroup> wfPrev = await G(prevFrom, prevTo, true, false, null);
        IReadOnlyList<ReportGroup> wfDays = await G(from, to, true, false, "day");
        IReadOnlyList<ReportGroup> setDays = await G(from, to, false, false, "day");
        IReadOnlyList<ReportGroup> setPeriods = r.Granularity == ReportGranularity.Day ? setDays : await G(from, to, false, false, Unit(r.Granularity));
        IReadOnlyList<ReportGroup> termNow = await G(from, to, false, true, null);
        IReadOnlyList<ReportGroup> termPrev = await G(prevFrom, prevTo, false, true, null);
        IReadOnlyList<ReportGroup> wfTermNow = await G(from, to, true, true, null);
        IReadOnlyList<ReportGroup> wfTermPrev = await G(prevFrom, prevTo, true, true, null);

        // Rules, one workflow at a time (rule names are unique per workflow only).
        var ruleSets = new List<RuleSet>();
        foreach (string id in r.Workflows)
        {
            RuleSet? set = await RulesAsync(id, from, to, prevFrom, prevTo, ct);
            if (set is not null) ruleSets.Add(set);
        }

        // Matches per day with data: the divisor that keeps ranges and terminals comparable.
        int dataDays = setNow?.DaysWithData ?? 0, prevDataDays = setPrev?.DaysWithData ?? 0;
        var notes = new List<string>();
        if (setNow is { Undated: > 0 })
        {
            notes.Add(Invariant($"{setNow.Undated} matches come from summaries without a day group. They are in the totals, not in the days and periods."));
        }
        if (dataDays == 0 && setNow is { Matched: > 0 })
        {
            dataDays = days;
            notes.Add("No summary has a day group, so per-day numbers divide by the calendar days of the range.");
        }
        if (prevDataDays == 0 && setPrev is { Matched: > 0 }) prevDataDays = Days(r.CompareFrom, r.CompareTo);
        if (setPrev is null)
        {
            notes.Add("The comparison range has no data, so there are no changes. Only rule failures can still be issues: " +
                "as on the Overview, a rule without failures before counts as new.");
        }
        notes.Add("A terminal checked with nothing found can have no summary for that day. Terminal PerDay therefore divides by the days with data of the whole range, not by the terminal's own days.");
        notes.Add("terminalsWithoutSummaries had summaries in the comparison range but none in the range: they were either not checked, or checked and clean.");

        // Coverage.
        HashSet<DateOnly> daysWithData = [.. setDays.Where(g => g.Period is not null).Select(g => g.Period!.Value)];
        HashSet<string> termNames = [.. termNow.Where(t => t.Terminal is not null).Select(t => t.Terminal!)];
        string[] withoutSummaries = [.. termPrev.Where(t => t.Terminal is not null && !termNames.Contains(t.Terminal!))
            .Select(t => t.Terminal!).Order(StringComparer.Ordinal)];
        var coverage = new ReportCoverage(
            daysWithData.Count, daysWithData.Count > 0 ? daysWithData.Min() : null, daysWithData.Count > 0 ? daysWithData.Max() : null,
            days - daysWithData.Count(d => d >= r.From && d <= r.To), Spans([.. EachDay(r.From, r.To).Where(d => !daysWithData.Contains(d))]),
            setNow?.TerminalsChecked ?? 0, withoutSummaries.Length, [.. withoutSummaries.Take(MaxWithoutSummaries)], setNow?.Undated ?? 0);

        // Rules per day, all workflows together, for the periods.
        Dictionary<DateOnly, ReportRuleCounts> rulesPerDay = ruleSets.SelectMany(s => s.DayOutcome)
            .Where(t => t.Day is not null).GroupBy(t => t.Day!.Value)
            .ToDictionary(g => g.Key, g => RuleCounts(g));

        ReportRuleCounts RulesIn(DateOnly start, DateOnly end) =>
            Add(rulesPerDay.Where(kv => kv.Key >= start && kv.Key <= end).Select(kv => kv.Value));

        // Periods.
        Dictionary<DateOnly, ReportGroup> periodGroups = setPeriods.Where(g => g.Period is not null).ToDictionary(g => g.Period!.Value);
        IReadOnlyList<PeriodSlot> slots = Periods(r.From, r.To, r.Granularity);
        IReadOnlyList<ReportPeriod> periods = MarkWorstAndBest([.. slots.Select(s => new ReportPeriod(
            s.Start, s.End, s.Label, Counts(periodGroups.GetValueOrDefault(s.Key)), RulesIn(s.Start, s.End), false, false))]);

        // Terminals.
        Dictionary<string, (long Instances, long Failures)> ruleByTerminal = ruleSets.SelectMany(s => s.TerminalOutcome)
            .Where(t => t.Terminal is not null).GroupBy(t => t.Terminal!)
            .ToDictionary(g => g.Key, g => (g.Sum(t => t.Count),
                g.Where(t => t.IsBad).Sum(t => t.Count)));
        Dictionary<string, ReportGroup> prevByTerminal = termPrev.Where(t => t.Terminal is not null).ToDictionary(t => t.Terminal!);
        ReportTerminalRow TerminalRow(ReportGroup t, int divisor)
        {
            double rate = Rate(t.Matched, Math.Max(divisor, 1)) ?? 0;
            double? prev = prevByTerminal.TryGetValue(t.Terminal!, out ReportGroup? p) ? Rate(p.Matched, prevDataDays) : null;
            (long ri, long rf) = ruleByTerminal.GetValueOrDefault(t.Terminal!);
            return new ReportTerminalRow(t.Terminal!, t.Matched, Round(rate), t.DaysWithData, t.Runs, prev is { } pr ? Round(pr) : null, ChangePct(rate, prev),
                ri, rf, ri > 0 ? Share(rf, ri) : null);
        }
        ReportTerminals terminals = RankTerminals([.. termNow.Where(t => t.Terminal is not null).Select(t => TerminalRow(t, dataDays))], r.Top);

        // Categories, all workflows together.
        ReportThresholds portal = ReportThresholds.From(await settings.EffectiveAsync(ct));
        ReportThresholds setThresholds = r.Workflows.Count == 1 && workflows.TryGetValue(r.Workflows[0], out Workflow? only)
            ? ReportThresholds.Parse(only.Thresholds, portal) : portal;
        IReadOnlyList<ReportCategory> topCategories = await CategoriesAsync(wf, from, to, r.Top, dataDays, prevFrom, prevTo, prevDataDays, ct);

        // Issues.
        var issues = new List<ReportIssue>();
        foreach (string id in r.Workflows)
        {
            ReportThresholds th = workflows.TryGetValue(id, out Workflow? w) ? ReportThresholds.Parse(w.Thresholds, portal) : portal;
            ReportCounts now = Counts(wfNow.FirstOrDefault(g => g.Workflow == id)), prev = Counts(wfPrev.FirstOrDefault(g => g.Workflow == id));
            RuleSet? own = ruleSets.FirstOrDefault(s => s.Workflow == id);
            if (now.Runs == 0 && await IsRulesOnlyAsync(workflows.GetValueOrDefault(id), ct))
            {
                // It has no rows, so no summaries: its data is what its rules found.
                if (own is null) continue;
                if (own.Rules.All(x => x.Current.Instances == 0) && own.Rules.Any(x => x.Previous.Instances > 0))
                {
                    issues.Add(new ReportIssue("no_data", id, id, 0, 0, null, $"No rule results of {id} in the range."));
                }
                issues.AddRange(RuleIssues(own, th));
                continue;
            }
            if (now.Runs == 0)
            {
                issues.Add(new ReportIssue("no_data", id, id, 0, prev.PerDay ?? 0, null,
                    $"No summaries of {id} in the range."));
                continue;
            }
            if (Rate(now.Matched, now.DaysWithData) is { } nowRate && Rate(prev.Matched, prev.DaysWithData) is { } prevRate
                && Grew(nowRate, prevRate, th.EventsRatio, th.EventsMinExtra))
            {
                issues.Add(new ReportIssue("workflow_events", id, id, Round(nowRate), Round(prevRate), Ratio(nowRate, prevRate),
                    Invariant($"{id}: {Round(nowRate)} events per day with data, against {Round(prevRate)} in the comparison range.")));
            }
            if (now.DaysWithData > 0 && prev.DaysWithData > 0)
            {
                Dictionary<string, ReportGroup> before = wfTermPrev.Where(g => g.Workflow == id && g.Terminal is not null).ToDictionary(g => g.Terminal!);
                issues.AddRange(wfTermNow.Where(g => g.Workflow == id && g.Terminal is not null)
                    .Select(g => (g.Terminal!, Now: (double)g.Matched / now.DaysWithData,
                        Prev: before.TryGetValue(g.Terminal!, out ReportGroup? b) ? (double)b.Matched / prev.DaysWithData : 0))
                    .Where(t => Grew(t.Now, t.Prev, th.TerminalRatio, th.TerminalMinExtra, fromZero: true))
                    .OrderByDescending(t => t.Now - t.Prev).Take(MaxSpikesPerWorkflow)
                    .Select(t => new ReportIssue("terminal_spike", id, t.Item1, Round(t.Now), Round(t.Prev), Ratio(t.Now, t.Prev),
                        Invariant($"Terminal {t.Item1} in {id}: {Round(t.Now)} events per day, against {Round(t.Prev)} in the comparison range."))));
            }
            int missing = days - wfDays.Count(g => g.Workflow == id && g.Period is not null);
            if (missing > 0 && wfDays.Any(g => g.Workflow == id && g.Period is not null))
            {
                issues.Add(new ReportIssue("missing_days", id, id, missing, 0, null, Invariant($"{id} has no data on {missing} of the {days} days.")));
            }
            if (own is not null) issues.AddRange(RuleIssues(own, th));
        }
        foreach (ReportCategory c in topCategories)
        {
            double nowRate = dataDays > 0 ? (double)c.Matched / dataDays : 0;
            double prevRate = prevDataDays > 0 ? (double)c.PreviousMatched / prevDataDays : 0;
            if (prevDataDays > 0 && Grew(nowRate, prevRate, setThresholds.EventsRatio, setThresholds.EventsMinExtra))
            {
                issues.Add(new ReportIssue("category_growth", null, $"{c.Name}: {c.Value}", Round(nowRate), Round(prevRate), Ratio(nowRate, prevRate),
                    Invariant($"{c.Name} {c.Value}: {Round(nowRate)} events per day, against {Round(prevRate)} in the comparison range.")));
            }
        }
        IReadOnlyList<ReportIssue> sorted = Sort(issues);

        // Summary.
        ReportCounts setCounts = Counts(setNow) with { PerDay = PerDay(setNow?.Matched ?? 0, dataDays) };
        ReportCounts setPrevCounts = Counts(setPrev) with { PerDay = PerDay(setPrev?.Matched ?? 0, prevDataDays) };
        var summary = new ReportSummary(setCounts, setPrevCounts,
            ChangePct(Rate(setCounts.Matched, dataDays), Rate(setPrevCounts.Matched, prevDataDays)),
            Add(ruleSets.SelectMany(s => s.Rules).Select(x => x.Current)), Add(ruleSets.SelectMany(s => s.Rules).Select(x => x.Previous)),
            [.. r.Workflows.Select(id =>
            {
                ReportCounts now = Counts(wfNow.FirstOrDefault(g => g.Workflow == id)), prev = Counts(wfPrev.FirstOrDefault(g => g.Workflow == id));
                return new ReportWorkflowSummary(id, workflows.GetValueOrDefault(id)?.Description, now, prev, ChangePct(now, prev),
                    ruleSets.FirstOrDefault(s => s.Workflow == id)?.Rules ?? []);
            })],
            sorted.Count);

        // The worst period up close.
        ReportDrillDown? drill = null;
        if (periods.FirstOrDefault(p => p.Worst) is { } worst)
        {
            (DateTimeOffset wFrom, DateTimeOffset wTo) = Instants(worst.Start, worst.End);
            Dictionary<DateOnly, ReportGroup> dayGroups = setDays.Where(g => g.Period is not null).ToDictionary(g => g.Period!.Value);
            // One level finer: a month into its weeks, a week into its days. A day has no parts.
            ReportGranularity? finer = r.Granularity switch
            {
                ReportGranularity.Month => ReportGranularity.Week,
                ReportGranularity.Week => ReportGranularity.Day,
                _ => null,
            };
            IReadOnlyList<ReportPeriod> parts = [];
            if (finer is { } f)
            {
                Dictionary<DateOnly, ReportGroup> partGroups = f == ReportGranularity.Day ? dayGroups
                    : (await G(wFrom, wTo, false, false, Unit(f))).Where(g => g.Period is not null).ToDictionary(g => g.Period!.Value);
                parts = MarkWorstAndBest([.. Periods(worst.Start, worst.End, f).Select(sl => new ReportPeriod(
                    sl.Start, sl.End, sl.Label, Counts(partGroups.GetValueOrDefault(sl.Key)), RulesIn(sl.Start, sl.End), false, false))]);
            }
            // The day with the most matches, for a look below a day.
            DateOnly? worstDay = EachDay(worst.Start, worst.End).Where(dayGroups.ContainsKey)
                .OrderByDescending(d => dayGroups[d].Matched).ThenBy(d => d).Select(d => (DateOnly?)d).FirstOrDefault();
            IReadOnlyList<ReportGroup> worstTerminals = await G(wFrom, wTo, false, true, null);
            int worstDivisor = Math.Max(worst.Counts.DaysWithData, 1);
            drill = new ReportDrillDown(worst,
                Invariant($"Highest events per day with data: {worst.Counts.PerDay} in {worst.Label}, against {setCounts.PerDay} over the whole range."),
                finer is { } fu ? Unit(fu) : null, parts, worstDay,
                [.. worstTerminals.Where(t => t.Terminal is not null && t.Matched > 0).OrderByDescending(t => t.Matched)
                    .ThenBy(t => t.Terminal, StringComparer.Ordinal).Take(r.Top).Select(t => TerminalRow(t, worstDivisor))],
                await CategoriesAsync(wf, wFrom, wTo, r.Top, worstDivisor, prevFrom, prevTo, prevDataDays, ct),
                worst.Start == worst.End);
        }

        // Charts. Over time, a point is a day in a daily report and a period otherwise: a year of daily points per
        // series would make the answer too big for a model. A period adds its days up (or takes their highest p95).
        string unit = Unit(r.Granularity);
        PeriodSlot[] axis = [.. slots];
        string[] x = [.. axis.Select(sl => sl.Label)];
        var charts = new List<ReportChart>();
        double?[] Daily(Func<DateOnly, double?> value, bool highest = false) => [.. axis.Select(sl =>
        {
            double?[] known = [.. EachDay(sl.Start, sl.End).Select(value).Where(v => v is not null)];
            return known.Length == 0 ? null : highest ? known.Max() : known.Sum();
        })];
        var perDaySeries = new List<ReportSeries>();
        foreach (string id in r.Workflows)
        {
            Dictionary<DateOnly, long> mine = wfDays.Where(g => g.Workflow == id && g.Period is not null).ToDictionary(g => g.Period!.Value, g => g.Matched);
            perDaySeries.Add(Series(id, x, Daily(d => mine.TryGetValue(d, out long m) ? m : null)));
        }
        if (r.Workflows.Count > 1)
        {
            Dictionary<DateOnly, long> all = setDays.Where(g => g.Period is not null).ToDictionary(g => g.Period!.Value, g => g.Matched);
            perDaySeries.Add(Series("all workflows", x, Daily(d => all.TryGetValue(d, out long m) ? m : null)));
        }
        charts.Add(new ReportChart("matches-over-time", "line", $"Matches per {unit}", "matches", null, x, perDaySeries));

        string[] px = [.. periods.Select(p => p.Label)];
        charts.Add(new ReportChart("matches-per-period", "bar", $"Matches per {Unit(r.Granularity)}", "matches", null, px,
        [
            Series("matches", px, [.. periods.Select(p => p.Counts.DaysWithData > 0 ? (double?)p.Counts.Matched : null)]),
            Series("events per day with data", px, [.. periods.Select(p => p.Counts.PerDay)]),
        ]));

        // One category name only (the one of the top value): a match counts once per category name, so stacking
        // several names would show several times the real number of matches. The top values only, none folded together.
        string? catName = topCategories.Count > 0 ? topCategories[0].Name : null;
        IReadOnlyList<CategorySeries> catDays = catName is null ? []
            : await categories.TotalsAsync(new CategoryFilter(null, wf, catName, from, to), true, CategorySeries, ct);
        if (catDays.Count > 0)
        {
            charts.Add(new ReportChart("categories-over-time", "stacked", $"Top {catName} values per {unit}", "matches", null, x,
                [.. catDays.Where(c => c.Day is not null).GroupBy(c => $"{c.Name}: {c.Value}")
                    .OrderByDescending(g => g.Sum(c => c.Matched)).ThenBy(g => g.Key, StringComparer.Ordinal)
                    .Select(g =>
                    {
                        Dictionary<DateOnly, long> byDay = g.GroupBy(c => c.Day!.Value).ToDictionary(d => d.Key, d => d.Sum(c => c.Matched));
                        return Series(g.Key, x, Daily(d => byDay.TryGetValue(d, out long m) ? m : daysWithData.Contains(d) ? 0 : null));
                    })]));
        }

        if (terminals.Worst.Count > 0)
        {
            string[] tx = [.. terminals.Worst.Select(t => t.Terminal)];
            charts.Add(new ReportChart("terminals-worst", "ranking", "Worst terminals, events per day with data", "events per day", null, tx,
            [
                Series("range", tx, [.. terminals.Worst.Select(t => (double?)t.PerDay)]),
                Series("comparison range", tx, [.. terminals.Worst.Select(t => t.PreviousPerDay)]),
            ]));
        }

        foreach (RuleSet s in ruleSets)
        {
            foreach (string rule in s.DayOutcome.Select(t => t.Rule).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
            {
                RuleTotal[] mine = [.. s.DayOutcome.Where(t => t.Rule == rule && t.Day is not null)];
                HashSet<DateOnly> ruleDays = [.. mine.Select(t => t.Day!.Value)];
                charts.Add(new ReportChart($"rule-outcomes:{s.Workflow}:{rule}", "stacked", $"{rule} outcomes per {unit}", "instances", s.Workflow, x,
                    [.. mine.Select(t => t.Outcome ?? "").Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(outcome =>
                    {
                        Dictionary<DateOnly, long> byDay = mine.Where(t => (t.Outcome ?? "") == outcome).ToDictionary(t => t.Day!.Value, t => t.Count);
                        return Series(outcome, x, Daily(d => byDay.TryGetValue(d, out long c) ? c : ruleDays.Contains(d) ? 0 : null));
                    })]));
            }
            RuleTotal[] timed = [.. s.DayPlain.Where(t => t.Day is not null && t.Durations.P95 is not null)];
            if (timed.Length > 0)
            {
                string p95Title = r.Granularity == ReportGranularity.Day ? "Rule p95 duration per day" : $"Rule p95 duration, highest day per {unit}";
                charts.Add(new ReportChart($"rule-p95:{s.Workflow}", "line", p95Title, "ms", s.Workflow, x,
                    [.. timed.GroupBy(t => t.Rule).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g =>
                    {
                        Dictionary<DateOnly, long> byDay = g.ToDictionary(t => t.Day!.Value, t => t.Durations.P95!.Value);
                        return Series(g.Key, x, Daily(d => byDay.TryGetValue(d, out long p) ? p : null, highest: true));
                    })]));
            }
        }

        var range = new ReportRange(r.Workflows, r.From, r.To, days, Unit(r.Granularity), r.CompareFrom, r.CompareTo, Days(r.CompareFrom, r.CompareTo));
        return new Report(range, coverage, summary, periods, drill, sorted, topCategories, terminals, charts, notes);
    }

    /// <summary>True for a workflow that only runs rules (<c>dataset.dashboard.role: "rules"</c>, docs/features/rules.md): it never has summaries.</summary>
    private async Task<bool> IsRulesOnlyAsync(Workflow? w, CancellationToken ct) =>
        w is not null && await db.WorkflowRevisions.AsNoTracking().Where(r => r.WorkflowId == w.Id && r.Revision == w.LatestRevision)
            .Select(r => r.Config).FirstOrDefaultAsync(ct) is { } config && Configs.Datasets.IsRulesOnly(Configs.Datasets.Dataset(config));

    private static (DateTimeOffset From, DateTimeOffset To) Instants(DateOnly from, DateOnly to) =>
        (new DateTimeOffset(from.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
         new DateTimeOffset(to.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero));

    private async Task<IReadOnlyList<ReportCategory>> CategoriesAsync(
        string wf, DateTimeOffset from, DateTimeOffset to, int top, int days, DateTimeOffset prevFrom, DateTimeOffset prevTo, int prevDays,
        CancellationToken ct)
    {
        IReadOnlyList<CategoryTotal> now = (await categories.TopAsync(new CategoryFilter(null, wf, null, from, to), 1, top, ct)).Items;
        // The comparison range is read for exactly these values, however far down its own ranking they are.
        IReadOnlyList<CategoryTotal> prev = now.Count == 0 ? []
            : (await categories.TopAsync(new CategoryFilter(null, wf, null, prevFrom, prevTo, Values: [.. now.Select(c => c.Value).Distinct(StringComparer.Ordinal)]),
                1, 500, ct)).Items;
        // Ties in a fixed order, not the database collation's, so the plain-tools path gives the same list.
        return [.. now.OrderByDescending(c => c.Matched).ThenBy(c => c.Name, StringComparer.Ordinal).ThenBy(c => c.Value, StringComparer.Ordinal).Select(c =>
        {
            long before = prev.FirstOrDefault(p => p.Name == c.Name && p.Value == c.Value)?.Matched ?? 0;
            double? nowRate = days > 0 ? (double)c.Matched / days : null, prevRate = prevDays > 0 ? (double)before / prevDays : null;
            return new ReportCategory(c.Name, c.Value, c.Matched, before, ChangePct(nowRate, prevRate));
        })];
    }

    private sealed record RuleSet(
        string Workflow, IReadOnlyList<ReportRuleSummary> Rules, IReadOnlyList<RuleTotal> DayOutcome, IReadOnlyList<RuleTotal> DayPlain,
        IReadOnlyList<RuleTotal> TerminalOutcome);

    private async Task<RuleSet?> RulesAsync(string workflow, DateTimeOffset from, DateTimeOffset to, DateTimeOffset prevFrom, DateTimeOffset prevTo, CancellationToken ct)
    {
        IReadOnlyList<RuleInfo> infos = await rules.ListAsync(workflow, ct);
        if (infos.Count == 0) return null;
        RuleFilter F(DateTimeOffset f, DateTimeOffset t) => new(workflow, null, null, null, null, f, t);
        IReadOnlyList<RuleTotal> plain = await rules.TotalsAsync(F(from, to), false, false, false, ct);
        IReadOnlyList<RuleTotal> outcome = await rules.TotalsAsync(F(from, to), false, false, true, ct);
        IReadOnlyList<RuleTotal> prevPlain = await rules.TotalsAsync(F(prevFrom, prevTo), false, false, false, ct);
        IReadOnlyList<RuleTotal> prevOutcome = await rules.TotalsAsync(F(prevFrom, prevTo), false, false, true, ct);
        IReadOnlyList<RuleTotal> dayOutcome = await rules.TotalsAsync(F(from, to), true, false, true, ct);
        IReadOnlyList<RuleTotal> dayPlain = await rules.TotalsAsync(F(from, to), true, false, false, ct);
        IReadOnlyList<RuleTotal> terminalOutcome = await rules.TotalsAsync(F(from, to), false, true, true, ct);
        ReportRuleSummary[] summaries = [.. plain.Concat(prevPlain).Select(t => t.Rule).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
            .Select(name => (Name: name, Info: infos.FirstOrDefault(i => i.Name == name)))
            .Select(x => (x.Name, x.Info, Display: x.Info?.Display ?? RuleDisplay.Default(x.Name)))
            .Select(x => new ReportRuleSummary(workflow, x.Name, x.Info?.Kind,
                RuleCounts(outcome.Where(t => t.Rule == x.Name), plain.FirstOrDefault(t => t.Rule == x.Name)),
                RuleCounts(prevOutcome.Where(t => t.Rule == x.Name), prevPlain.FirstOrDefault(t => t.Rule == x.Name)),
                x.Display.Question, x.Display.CaseOne, x.Display.CaseMany, x.Display.CaseIsProblem))];
        return summaries.Length == 0 ? null : new RuleSet(workflow, summaries, dayOutcome, dayPlain, terminalOutcome);
    }

    /// <summary>The Overview's failure and slowness signals (daph overview/attention.ts), over the range against the comparison range.</summary>
    private static IEnumerable<ReportIssue> RuleIssues(RuleSet s, ReportThresholds th)
    {
        foreach (ReportRuleSummary rule in s.Rules)
        {
            ReportRuleCounts now = rule.Current, prev = rule.Previous;
            if (rule.CaseIsProblem)
            {
                // Every case is a problem, so its share says nothing: compare how long they lasted together.
                if (now.BadMs > 0 && now.BadMs >= th.FailRatio * prev.BadMs)
                {
                    double hours = now.BadMs / 3_600_000d, prevHours = prev.BadMs / 3_600_000d;
                    yield return new ReportIssue("rule_time", s.Workflow, rule.Rule, Round(hours), Round(prevHours), Ratio(hours, prevHours),
                        Invariant($"{rule.Question} {now.Failures} {(now.Failures == 1 ? rule.CaseOne : rule.CaseMany)}, {Round(hours)} hours in all, against {Round(prevHours)} hours in the comparison range."));
                }
                continue;
            }
            double share = now.FailureShare ?? 0, prevShare = prev.FailureShare ?? 0;
            if (now.Failures >= th.FailMin && now.Failures > 0 && (prevShare <= 0 || share >= th.FailRatio * prevShare))
            {
                yield return new ReportIssue("rule_failures", s.Workflow, rule.Rule, share, prevShare, Ratio(share, prevShare),
                    Invariant($"{rule.Question} {now.Failures} of {now.Instances} {rule.CaseMany} went wrong ({Round(share * 100)}%), against {Round(prevShare * 100)}% in the comparison range."));
            }
            if (now.Timed >= th.SlowMin && now.P95Ms is { } p95 && prev.P95Ms is { } prevP95 && prevP95 > 0 && p95 >= th.SlowRatio * prevP95)
            {
                yield return new ReportIssue("rule_slow", s.Workflow, rule.Rule, p95, prevP95, Ratio(p95, prevP95),
                    Invariant($"{rule.Question} The slowest 5% of {now.Timed} {rule.CaseMany} took {p95} ms or longer, against {prevP95} ms in the comparison range."));
            }
        }
    }
}
