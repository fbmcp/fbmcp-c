// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Fbmcp.Api.Core.Dashboards;
using Fbmcp.Api.Core.Measures;
using Fbmcp.Api.Core.Query;
using Fbmcp.Api.Core.ReportDocuments;
using Fbmcp.Api.Core.Reports;
using Fbmcp.Api.Core.Rules;
using Fbmcp.Api.Core.Search;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;
using static Fbmcp.Api.Core.AutoReports.ReportWords;

namespace Fbmcp.Api.Core.AutoReports;

/// <summary>What to build: a workspace, its days, the days to compare with, and those in words ("the week before").</summary>
internal sealed record BuildRequest(ReportWorkspace Workspace, ReportRecipe Recipe, ReportSpanDays Days, ReportSpanDays Before, string BeforeWords, DateTimeOffset At);

/// <summary>
/// A chart's numbers as daph keeps and draws them (daph's <c>ChartSnapshot</c>, src/app/data/models/reports.ts): one value
/// per label in each series, null where there is no data.
/// </summary>
internal sealed record ChartNumbers(string Shape, IReadOnlyList<string> Labels, IReadOnlyList<ChartNumbersSeries> Series, DateTimeOffset At);

internal sealed record ChartNumbersSeries(string Name, IReadOnlyList<double?> Values);

/// <summary>
/// Turns a recipe into the blocks of a report: numbers, charts and plain sentences,
/// without AI. It knows roles, slots, rules and measures, but no vertical. Fields marked personal are never read.
/// </summary>
internal sealed class ReportBuilder(
    FbmcpDbContext db, ReportService reports, ReportQueries counts, MeasureQueries measures, CategoryQueries categories,
    RuleQueries rules, RuleResults ruleResults)
{
    private const int MaxIssues = 8;
    private const int MaxRuleFigures = 4;
    private const int MaxGroups = 5;
    private const int MaxNamedSources = 12;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>A key figure with what the summary says about it.</summary>
    private sealed record Figure(string Label, string Value, string? Note, double? ChangePct);

    /// <summary>A rule's results in the report's days and in the days before.</summary>
    private sealed record RuleNumbers(RuleInfo Rule, RuleResult Now, RuleResult Before)
    {
        public RuleDisplay Display => Rule.Display;

        public static long Bad(RuleDisplay d, RuleGroup g) => g.Outcomes.Where(o => d.IsBad(o.Key)).Sum(o => o.Value);

        public string Cases(long n) => Plural(n, Display.CaseOne, Display.CaseMany);
    }

    /// <summary>Everything the sections share, read once.</summary>
    private sealed record Context(
        BuildRequest R, IReadOnlySet<DateOnly> DataDays, IReadOnlySet<DateOnly> DataDaysBefore, IReadOnlyList<RuleNumbers> Rules,
        IReadOnlyList<Figure> Figures, IReadOnlyList<ReportIssue> Issues)
    {
        public bool SameDays => DataDays.Count == DataDaysBefore.Count;

        /// <summary>The change of something that adds up over days: per day with data, so a gap does not look like an improvement.</summary>
        public double? Change(double now, double before) => DataDays.Count == 0 || DataDaysBefore.Count == 0
            ? null : ReportMath.ChangePct(now / DataDays.Count, before / DataDaysBefore.Count);

        /// <summary>"+12% on the week before (40)".</summary>
        public string? Note(double? change, string before) => DataDaysBefore.Count == 0 ? null
            : ReportWords.Change(change) is { } c ? $"{c}{(SameDays ? "" : " per day")} on {R.BeforeWords} ({before})"
            : $"{before} {R.BeforeWords}";
    }

    /// <summary>The report's blocks, or null when the days hold no data at all.</summary>
    public async Task<IReadOnlyList<ReportBlock>?> BuildAsync(BuildRequest r, CancellationToken ct)
    {
        IReadOnlySet<DateOnly> days = await DaysWithDataAsync(r.Workspace.Ids, r.Days, ct);
        if (days.Count == 0) return null;
        IReadOnlySet<DateOnly> daysBefore = await DaysWithDataAsync(r.Workspace.Ids, r.Before, ct);
        var c = new Context(r, days, daysBefore, await RulesAsync(r, ct), [], []);
        c = c with { Figures = await FiguresAsync(c, ct) };
        c = c with { Issues = await IssuesAsync(c, ct) };

        var blocks = new List<ReportBlock>();
        foreach (RecipeSection s in r.Recipe.Sections)
        {
            IReadOnlyList<ReportBlock> body = s.Kind switch
            {
                SectionKinds.Summary => [Paragraph(SummaryText(c))],
                SectionKinds.Figures => FigureBlocks(c),
                SectionKinds.Issues => [Paragraph(IssuesText(c))],
                SectionKinds.Rules => RuleBlocks(c),
                SectionKinds.Ranking => await RankingAsync(c, s, ct),
                SectionKinds.Breakdown => await BreakdownAsync(c, s, ct),
                SectionKinds.Coverage => [Paragraph(await CoverageTextAsync(c, s, ct))],
                _ => throw new InvalidOperationException($"unknown section kind '{s.Kind}'"),
            };
            if (body.Count == 0) continue;
            if (s.Heading is { } h) blocks.Add(Heading(Named(h, r.Workspace), 1));
            blocks.AddRange(body);
        }
        return Numbered(blocks);
    }

    /// <summary>The one report that says a feed has stopped.</summary>
    public static IReadOnlyList<ReportBlock> NoData(ReportWorkspace w, ReportSpanDays days, DateTimeOffset newest) => Numbered(
    [
        Heading("No new data", 1),
        Paragraph($"**No data arrived for {days.Words}.** The newest data of {w.Title} is from {newest.UtcDateTime.ToString("d MMM yyyy HH:mm", System.Globalization.CultureInfo.InvariantCulture)} UTC."
            + "\nCheck that the files or the source still arrive. The next report is made when new data does."),
    ]);

    /// <summary>The newest event of these workflows that is not in the future; null without any dated data.</summary>
    public async Task<DateTimeOffset?> NewestAsync(IReadOnlyList<string> workflows, DateTimeOffset now, CancellationToken ct)
    {
        string[] ids = [.. workflows];
        DateTimeOffset? newest = await db.Database.SqlQuery<DateTimeOffset?>($"""
            SELECT max(t) AS "Value" FROM (
                SELECT max(last_ts) AS t FROM run_summaries WHERE workflow = ANY({ids}) AND matched > 0 AND last_ts <= {now}
                UNION ALL
                SELECT max(last_ts) FROM run_rule_summaries WHERE workflow = ANY({ids}) AND last_ts <= {now}
            ) x
            """).SingleAsync(ct);
        if (newest is not null) return newest;
        // Data without summaries: its measures say the day only.
        string today = ReportMath.Iso(DateOnly.FromDateTime(now.UtcDateTime));
        string? day = await db.Database.SqlQuery<string?>($"""
            SELECT max(day) AS "Value" FROM run_measures WHERE workflow = ANY({ids}) AND day <> '' AND day <= {today}
            """).SingleAsync(ct);
        return day is null ? null : new DateTimeOffset(DateOnly.ParseExact(day, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)
            .ToDateTime(new TimeOnly(23, 59, 59)), TimeSpan.Zero);
    }

    /// <summary>The days of the span on which any of the workflows has rows or rule results.</summary>
    private async Task<IReadOnlySet<DateOnly>> DaysWithDataAsync(IReadOnlyList<string> workflows, ReportSpanDays span, CancellationToken ct)
    {
        string[] ids = [.. workflows];
        string from = ReportMath.Iso(span.From), to = ReportMath.Iso(span.To);
        List<string> days = await db.Database.SqlQuery<string>($"""
            SELECT day AS "Value" FROM (
                SELECT coalesce(nullif(group_values->>'day', ''), to_char(last_ts AT TIME ZONE 'UTC', 'YYYY-MM-DD')) AS day
                FROM run_summaries WHERE workflow = ANY({ids}) AND matched > 0
                UNION
                SELECT day FROM run_measures WHERE workflow = ANY({ids}) AND dimension = ''
                UNION
                SELECT day FROM run_rule_summaries WHERE workflow = ANY({ids})
            ) d WHERE day >= {from} AND day <= {to} AND length(day) = 10
            """).ToListAsync(ct);
        return days.Select(d => DateOnly.ParseExact(d, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)).ToHashSet();
    }

    // Rules

    private async Task<IReadOnlyList<RuleNumbers>> RulesAsync(BuildRequest r, CancellationToken ct)
    {
        var found = new List<RuleNumbers>();
        foreach (ReportWorkflow w in r.Workspace.Workflows)
        {
            foreach (RuleInfo rule in (await rules.ListAsync(w.Id, ct)).Where(x => x is { InConfig: true, HasResults: true } && x.Display.Show != "never"))
            {
                if (rule.Condition?.By is { } by && !w.MayShow(by)) continue;
                RuleResult now, before;
                try
                {
                    now = await ResultAsync(rule, r.Days, ct);
                    before = await ResultAsync(rule, r.Before, ct);
                }
                catch (QueryRefusedException)
                {
                    // The rule's own section on the dashboard says what is wrong with it; the report goes on without it.
                    continue;
                }
                var numbers = new RuleNumbers(rule, now, before);
                if (rule.Display.Show == "problems" && RuleNumbers.Bad(rule.Display, now.Total) == 0) continue;
                found.Add(numbers);
            }
        }
        return found;
    }

    private async Task<RuleResult> ResultAsync(RuleInfo rule, ReportSpanDays days, CancellationToken ct)
    {
        if (rule.Condition is not null || rule.WritesRows)
        {
            RuleResult result = await ruleResults.LoadAsync(rule, new RuleResultFilter(days.Start, days.End, null, [], MaxItems: 1, MaxGroups: 200), ct);
            if (result.Total.Cases > 0 || rule.Condition is not null) return result;
        }
        // A rule that keeps no rows, or whose rows retention deleted, has only its totals. Without them "none" would be wrong.
        RuleTotal[] totals = [.. (await rules.TotalsAsync(new RuleFilter(rule.Workflow, rule.Name, null, null, null, days.Start, days.End), false, false, true, ct))
            .Where(t => !rule.Display.IsHidden(t.Outcome))];
        var all = new RuleGroup(null, totals.Sum(t => t.Count), totals.ToDictionary(t => t.Outcome ?? "", t => t.Count, StringComparer.Ordinal),
            totals.Sum(t => t.TotalMs), totals.Where(t => t.IsBad).Sum(t => t.TotalMs), null, totals.Max(t => t.Durations.Max), null, null, null, null);
        return new RuleResult(days.Start, days.End, all, [], 0, "day", [], []);
    }

    /// <summary>A rule's result as one sentence, its main part in bold.</summary>
    private static string RuleSentence(RuleNumbers n)
    {
        RuleGroup g = n.Now.Total;
        if (g.Cases == 0) return $"**No {n.Display.CaseMany}.**";
        long bad = RuleNumbers.Bad(n.Display, g);
        if (n.Display.CaseIsProblem || bad == 0)
        {
            string time = g.TotalMs > 0 ? $", {Length(g.TotalMs)} in all" : "";
            string fine = !n.Display.CaseIsProblem && n.Display.Outcomes.Values.Any(o => o.Tone == RuleDisplay.Bad) ? " None went wrong." : "";
            return $"**{Count(g.Cases)} {n.Cases(g.Cases)}{time}.**{fine}";
        }
        return $"**{Count(bad)} of {Count(g.Cases)} {n.Display.CaseMany} went wrong ({Share((double)bad / g.Cases)}).**";
    }

    private static string RuleBefore(Context c, RuleNumbers n)
    {
        if (c.DataDaysBefore.Count == 0) return "";
        RuleGroup b = n.Before.Total;
        string words = char.ToUpperInvariant(c.R.BeforeWords[0]) + c.R.BeforeWords[1..];
        if (b.Cases == 0) return $" {words}: none.";
        long bad = RuleNumbers.Bad(n.Display, b);
        return n.Display.CaseIsProblem || bad == 0
            ? $" {words}: {Count(b.Cases)}{(b.TotalMs > 0 ? $", {Length(b.TotalMs)}" : "")}."
            : $" {words}: {Count(bad)} of {Count(b.Cases)} ({Share((double)bad / b.Cases)}).";
    }

    private static List<ReportBlock> RuleBlocks(Context c)
    {
        var blocks = new List<ReportBlock>();
        foreach (RuleNumbers n in c.Rules)
        {
            RuleGroup g = n.Now.Total;
            blocks.Add(Heading(n.Display.Question, 1));
            string longest = g.MaxMs is > 0 and { } max && g.Cases > 1 ? $" The longest took {Length(max)}." : "";
            blocks.Add(Paragraph(RuleSentence(n) + longest + RuleBefore(c, n)));
            if (g.Cases == 0) continue;
            if (RuleTrend(c, n) is { } trend) blocks.Add(trend);
            if (RuleTable(c, n) is { } table) blocks.Add(table);
        }
        return blocks;
    }

    private static ReportBlock? RuleTrend(Context c, RuleNumbers n)
    {
        if (n.Now.Trend.Count < 2) return null;
        bool hours = n.Display.CaseIsProblem && n.Now.Total.TotalMs > 0, bad = !n.Display.CaseIsProblem && RuleNumbers.Bad(n.Display, n.Now.Total) > 0;
        bool hourly = n.Now.TrendBucket == "hour";
        double? Of(RuleTrendPoint p)
        {
            // A day without data is a gap, not a day without cases.
            if (p.Cases == 0 && p.TotalMs == 0 && !c.DataDays.Contains(DateOnly.FromDateTime(p.Start.UtcDateTime))) return null;
            return hours ? Math.Round(p.TotalMs / 3_600_000d, 2) : bad ? p.Outcomes.Where(o => n.Display.IsBad(o.Key)).Sum(o => o.Value) : p.Cases;
        }
        string per = hourly ? "hour" : "day", name = hours ? $"Hours of {n.Display.CaseMany}" : bad ? "Went wrong" : Capital(n.Display.CaseMany);
        return Chart($"{name} per {per}", null, "bars",
            [.. n.Now.Trend.Select(p => p.Start.UtcDateTime.ToString(hourly ? "yyyy-MM-dd HH:mm" : "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture))],
            [new ChartNumbersSeries(name, [.. n.Now.Trend.Select(Of)])], c.R.At);
    }

    private static ReportBlock? RuleTable(Context c, RuleNumbers n)
    {
        if (n.Display.SplitBy is not { } split) return null;
        RuleGroup[] groups = [.. n.Now.Groups.Where(g => g.Cases > 0 && g.Key is not null)
            .OrderByDescending(g => RuleNumbers.Bad(n.Display, g)).ThenByDescending(g => g.BadMs).ThenByDescending(g => g.Cases).ThenBy(g => g.Key, StringComparer.Ordinal)];
        if (groups.Length == 0) return null;
        bool problem = n.Display.CaseIsProblem, times = n.Now.Total.TotalMs > 0;
        ReportWorkflow? w = c.R.Workspace.Workflows.FirstOrDefault(x => x.Id == n.Rule.Workflow);
        string by = split is "terminal" or "@source" ? c.R.Workspace.EntityLabel : w?.Field(split).Label ?? RuleDisplay.Words(split);
        List<string> columns = [by, Capital(n.Display.CaseMany)];
        if (!problem) columns.Add("Went wrong");
        if (times) columns.AddRange(["Hours in all", "Longest"]);
        return new ReportBlock
        {
            Type = "table",
            Columns = columns,
            Title = groups.Length > MaxGroups ? $"The {MaxGroups} worst of {groups.Length}" : null,
            Rows = [.. groups.Take(MaxGroups).Select(g =>
            {
                List<string> row = [Plain(g.Key), Count(g.Cases)];
                if (!problem) row.Add(Count(RuleNumbers.Bad(n.Display, g)));
                if (times) row.AddRange([Hours(g.TotalMs), g.MaxMs is { } m ? Length(m) : "–"]);
                return (IReadOnlyList<string>)row;
            })],
        };
    }

    // Key figures

    private async Task<IReadOnlyList<Figure>> FiguresAsync(Context c, CancellationToken ct)
    {
        var figures = new List<Figure>();
        foreach (RecipeSection s in c.R.Recipe.Sections.Where(s => s.Kind == SectionKinds.Figures))
        {
            if (s.Rules)
            {
                figures.AddRange(c.Rules.Where(n => n.Display.CaseIsProblem || RuleNumbers.Bad(n.Display, n.Now.Total) > 0).Take(MaxRuleFigures).Select(n => RuleFigure(c, n)));
            }
            var named = new HashSet<string>((s.Figures ?? []).Where(f => f.Role != "*").Select(f => f.Role), StringComparer.Ordinal);
            foreach (RecipeFigure f in s.Figures ?? [])
            {
                if (f.Role == "*")
                {
                    foreach (ReportWorkflow w in c.R.Workspace.WithRows.Where(w => w.Role is null || !named.Contains(w.Role)))
                    {
                        figures.Add(await CountFigureAsync(c, w.Title, [w], ct));
                    }
                    continue;
                }
                ReportWorkflow[] mine = [.. c.R.Workspace.WithRows.Where(w => w.Role == f.Role)];
                if (mine.Length == 0) continue;
                if (f.Slot is null) figures.Add(await CountFigureAsync(c, f.Label ?? RuleDisplay.Words(f.Role), mine, ct));
                else figures.AddRange(await MeasureFiguresAsync(c, f, mine, ct));
            }
        }
        return figures;
    }

    private static Figure RuleFigure(Context c, RuleNumbers n)
    {
        RuleGroup now = n.Now.Total, before = n.Before.Total;
        if (n.Display.CaseIsProblem)
        {
            double? change = c.Change(now.Cases, before.Cases);
            string time = now.TotalMs > 0 ? $"{Length(now.TotalMs)}. " : "";
            return new Figure(Label(n.Display.CaseMany), Count(now.Cases), Short(time + c.Note(change, Count(before.Cases))), change);
        }
        long bad = RuleNumbers.Bad(n.Display, now), badBefore = RuleNumbers.Bad(n.Display, before);
        double? pct = c.Change(bad, badBefore);
        return new Figure(Label($"{n.Display.CaseMany} gone wrong"), Count(bad), Short($"of {Count(now.Cases)}. {c.Note(pct, Count(badBefore))}"), pct);
    }

    private async Task<Figure> CountFigureAsync(Context c, string label, IReadOnlyList<ReportWorkflow> workflows, CancellationToken ct)
    {
        long now = await MatchedAsync(workflows, c.R.Days, ct), before = await MatchedAsync(workflows, c.R.Before, ct);
        double? change = c.Change(now, before);
        return new Figure(Label(label), Count(now), c.Note(change, Count(before)), change);
    }

    private async Task<long> MatchedAsync(IReadOnlyList<ReportWorkflow> workflows, ReportSpanDays days, CancellationToken ct) =>
        (await counts.GroupsAsync(Csv(workflows), days.Start, days.End, false, false, null, ct)).Sum(g => g.Matched);

    private async Task<IReadOnlyList<Figure>> MeasureFiguresAsync(Context c, RecipeFigure f, IReadOnlyList<ReportWorkflow> workflows, CancellationToken ct)
    {
        var found = new List<Figure>();
        if (workflows.FirstOrDefault(w => w.Slot(f.Slot).Count > 0) is not { } w) return found;
        foreach (ReportField field in w.Slot(f.Slot).Where(w.MayShow).Select(w.Field))
        {
            if (await MeasureAsync(w, field, c.R.Days, ct) is not { } now) continue;
            double? before = await MeasureAsync(w, field, c.R.Before, ct);
            // A total grows with the days; an average does not.
            double? change = before is not { } b ? null : field.Agg is "sum" or "count" ? c.Change(now, b) : ReportMath.ChangePct(now, b);
            string? note = before is not { } p ? null
                : ReportWords.Change(change) is { } words ? $"{words}{(field.Agg is "sum" or "count" && !c.SameDays ? " per day" : "")} on {c.R.BeforeWords} ({Value(p, field)})"
                : $"{Value(p, field)} {c.R.BeforeWords}";
            found.Add(new Figure(Label(f.Label ?? field.Label), Value(now, field), Short(note), change));
        }
        return found;
    }

    private async Task<double?> MeasureAsync(ReportWorkflow w, ReportField f, ReportSpanDays days, CancellationToken ct) =>
        (await measures.TopAsync(new MeasureFilter(w.Id, "", f.Name, days.From, days.To.AddDays(1)), "n", true, 1, 1, ct)).Items is [var t, ..] ? Of(t, f.Agg) : null;

    private static double? Of(MeasureTotal t, string agg) => t.N == 0 ? null : agg switch
    {
        "sum" => t.Sum,
        "count" => t.N,
        "min" => t.Min,
        "max" => t.Max,
        "p10" => t.P10,
        "p50" => t.P50,
        "p90" => t.P90,
        _ => t.Mean,
    };

    private static List<ReportBlock> FigureBlocks(Context c) =>
        [.. c.Figures.Chunk(ReportDocumentService.MaxKpis).Select(f => new ReportBlock
        {
            Type = "kpis", Kpis = [.. f.Select(x => new ReportKpi(x.Label, x.Value, x.Note))],
        })];

    // What needs attention

    private async Task<IReadOnlyList<ReportIssue>> IssuesAsync(Context c, CancellationToken ct)
    {
        string[] kinds = [.. c.R.Recipe.Sections.Where(s => s.Kind == SectionKinds.Issues).SelectMany(s => s.Issues ?? [])];
        if (kinds.Length == 0) return [];
        BuildRequest r = c.R;
        Report report = await reports.BuildAsync(new ReportRequest(r.Workspace.Ids, r.Days.From, r.Days.To, r.Before.From, r.Before.To,
            ReportMath.Auto(r.Days.Days), 10), ct);
        // A rule left out of the report (never shown, or not readable) is no issue in it either.
        return [.. report.Issues.Where(i => kinds.Contains(i.Kind, StringComparer.Ordinal)
            && (!IsRule(i) || c.Rules.Any(n => n.Rule.Workflow == i.Workflow && n.Rule.Name == i.Subject)))];
    }

    private static bool IsRule(ReportIssue i) => i.Kind.StartsWith("rule_", StringComparison.Ordinal);

    private static string IssueText(Context c, ReportIssue i)
    {
        string workflow = c.R.Workspace.Workflows.FirstOrDefault(w => w.Id == i.Workflow)?.Title ?? i.Workflow ?? "";
        string from = i.Previous > 0 ? $"up from {Number(i.Previous)}" : "new since then";
        if (IsRule(i))
        {
            // The rule's own numbers, so the list and its section never disagree.
            RuleNumbers n = c.Rules.First(x => x.Rule.Workflow == i.Workflow && x.Rule.Name == i.Subject);
            return i.Kind == "rule_slow"
                ? $"**{Plain(n.Display.Question)}** The slowest 5% took {Length((long)i.Current)} or longer, against {Length((long)i.Previous)}."
                : $"{Plain(n.Display.Question)} {RuleSentence(n)}{RuleBefore(c, n)}";
        }
        return i.Kind switch
        {
            "no_data" => $"**{workflow} has no data** for these days.",
            "workflow_events" => $"**{workflow}: {Number(i.Current)} a day**, {from}.",
            "terminal_spike" => $"**{c.R.Workspace.EntityLabel} {Plain(i.Subject)}: {Number(i.Current)} a day** in {ReportWords.Lower(workflow)}, {from}.",
            "category_growth" => $"**{Plain(i.Subject)}: {Number(i.Current)} a day**, {from}.",
            _ => Plain(i.Detail),
        };
    }

    private static string IssuesText(Context c)
    {
        if (c.DataDaysBefore.Count == 0 && c.Issues.Count == 0) return $"There is no data from {c.R.BeforeWords} to compare with, so changes cannot be judged yet.";
        if (c.Issues.Count == 0) return $"**Nothing stands out** against {c.R.BeforeWords}.";
        IEnumerable<string> lines = c.Issues.Take(MaxIssues).Select(i => "- " + IssueText(c, i));
        if (c.Issues.Count > MaxIssues) lines = lines.Append($"- And {Count(c.Issues.Count - MaxIssues)} more.");
        return string.Join('\n', lines);
    }

    private static string SummaryText(Context c)
    {
        const int Shown = 3;
        var lines = new List<string>
        {
            c.Issues.Count == 0
                ? c.DataDaysBefore.Count == 0 ? $"**This is the first report with data.** There is none from {c.R.BeforeWords} to compare with." : $"**Nothing stands out** against {c.R.BeforeWords}."
                : $"**{Count(c.Issues.Count)} {Plural(c.Issues.Count, "thing needs", "things need")} attention{(c.Issues.Count > Shown ? $". The first {Shown}" : "")}:**",
        };
        lines.AddRange(c.Issues.Take(Shown).Select(i => "- " + IssueText(c, i)));

        // Then what happened, whether or not it stands out. The rules first: they say more than how often something was logged.
        var rest = new List<string>();
        rest.AddRange(c.Rules.Where(n => RuleNumbers.Bad(n.Display, n.Now.Total) > 0
                && !c.Issues.Take(Shown).Any(i => IsRule(i) && i.Workflow == n.Rule.Workflow && i.Subject == n.Rule.Name))
            .Take(3).Select(n => $"- {Plain(n.Display.Question)} {RuleSentence(n)}{RuleBefore(c, n)}"));
        HashSet<string> rules = [.. c.Rules.SelectMany(n => new[] { Label(n.Display.CaseMany), Label($"{n.Display.CaseMany} gone wrong") })];
        rest.AddRange(c.Figures.Where(f => !rules.Contains(f.Label) && f.ChangePct is { } p && Math.Abs(p) >= 10)
            .OrderByDescending(f => Math.Abs(f.ChangePct!.Value)).Take(3).Select(f => $"- {f.Label}: {f.Value}, {f.Note}."));
        if (rest.Count > 0) lines.AddRange(["", c.Issues.Count == 0 ? "The main results and changes:" : "Other results and changes:", .. rest]);
        if (c.DataDays.Count < c.R.Days.Days)
        {
            lines.AddRange(["", $"There is data on {c.DataDays.Count} of the {c.R.Days.Days} days."]);
        }
        return string.Join('\n', lines);
    }

    // Ranking and breakdown

    private async Task<IReadOnlyList<ReportBlock>> RankingAsync(Context c, RecipeSection s, CancellationToken ct)
    {
        IReadOnlyList<ReportWorkflow> workflows = c.R.Workspace.OfRoles(s.Roles);
        ReportWorkflow w = workflows.FirstOrDefault(x => x.Slot(s.Slot).Count > 0) ?? workflows[0];
        string by = w.Slot(s.Slot) is [var slot, ..] ? slot : "@source";
        ReportField? measure = w.Slot(s.Measure).Where(w.MayShow).Select(w.Field).FirstOrDefault();
        List<(string Name, double Now, double? Before)> rows;
        string label, what;
        TileSpec? spec = null;
        if (by == "@source" && measure is null)
        {
            // Sources add up over the workflows.
            string ids = Csv(workflows);
            Dictionary<string, long> before = await BySourceAsync(ids, c.R.Before, ct);
            rows = [.. (await BySourceAsync(ids, c.R.Days, ct)).Select(x => (x.Key, (double)x.Value, (double?)before.GetValueOrDefault(x.Key)))];
            (label, what) = (c.R.Workspace.EntityLabel, workflows.Count == 1 ? workflows[0].Title : "Events");
            if (workflows.Count <= TileSpecs.MaxWorkflows)
            {
                spec = new TileSpec
                {
                    Kind = TileKind.Terminals,
                    Title = Title(Named(s.Heading ?? "{entities}", c.R.Workspace)),
                    From = c.R.Days.Start,
                    To = c.R.Days.End,
                    Limit = 10,
                    Workflow = workflows.Count == 1 ? workflows[0].Id : null,
                    Workflows = workflows.Count > 1 ? [.. workflows.Select(x => x.Id)] : null,
                };
            }
        }
        else
        {
            if (by != "@source" && !w.MayShow(by)) return [];
            async Task<IReadOnlyList<MeasureTotal>> Read(ReportSpanDays d) =>
                (await measures.TopAsync(new MeasureFilter(w.Id, by, measure?.Name ?? "", d.From, d.To.AddDays(1)), "n", true, 1, 500, ct)).Items;
            double? Rank(MeasureTotal t) => measure is null ? t.N : Of(t, measure.Agg);
            Dictionary<string, double?> before = (await Read(c.R.Before)).ToDictionary(t => t.Value, Rank, StringComparer.Ordinal);
            rows = [.. (await Read(c.R.Days)).Where(t => Rank(t) is not null).Select(t => (t.Value, Rank(t)!.Value, before.GetValueOrDefault(t.Value)))];
            (label, what) = (by == "@source" ? c.R.Workspace.EntityLabel : w.Field(by).Label, measure?.Label ?? w.Title);
        }
        rows = [.. rows.Where(r => r.Now > 0).OrderByDescending(r => r.Now).ThenBy(r => r.Name, StringComparer.Ordinal)];
        if (rows.Count == 0) return [];
        string Show(double v) => measure is null ? Count(v) : Value(v, measure);
        bool adds = measure is null || measure.Agg is "sum" or "count";
        double total = rows.Sum(r => r.Now);
        (string top, double most, _) = rows[0];
        string sentence = rows.Count == 1 ? $"Only **{Plain(top)}** has any: {Show(most)}."
            : adds ? $"**{Plain(top)}** has the most: {Show(most)}, {Share(most / total)} of all {Count(rows.Count)} {Many(label)}."
            : $"**{Plain(top)}** is highest with {Show(most)}, **{Plain(rows[^1].Name)}** lowest with {Show(rows[^1].Now)}.";
        var shown = rows.Take(10).ToList();
        var table = new ReportBlock
        {
            Type = "table",
            Columns = [label, what, Capital(c.R.BeforeWords), "Change"],
            Rows = [.. shown.Select(r => (IReadOnlyList<string>)
            [
                Plain(r.Name), Show(r.Now), r.Before is { } b && c.DataDaysBefore.Count > 0 ? Show(b) : "–",
                r.Before is not { } p || c.DataDaysBefore.Count == 0 ? "–"
                    : p == 0 ? "new" : ReportWords.Change(adds ? c.Change(r.Now, p) : ReportMath.ChangePct(r.Now, p)) ?? "–",
            ])],
            Text = c.SameDays || !adds || c.DataDaysBefore.Count == 0 ? null : "Changes are per day with data.",
        };
        ReportBlock chart = Chart(Title(what), spec, "bars", [.. shown.Select(r => Plain(r.Name))], [new ChartNumbersSeries(what, [.. shown.Select(r => (double?)r.Now)])], c.R.At);
        return [Paragraph(sentence), chart, table];
    }

    private async Task<Dictionary<string, long>> BySourceAsync(string workflows, ReportSpanDays d, CancellationToken ct) =>
        (await counts.GroupsAsync(workflows, d.Start, d.End, false, true, null, ct)).Where(g => g.Terminal is not null)
            .ToDictionary(g => g.Terminal!, g => g.Matched, StringComparer.Ordinal);

    private async Task<IReadOnlyList<ReportBlock>> BreakdownAsync(Context c, RecipeSection s, CancellationToken ct)
    {
        const int Top = 8;
        var blocks = new List<ReportBlock>();
        foreach (ReportWorkflow w in c.R.Workspace.OfRoles(s.Roles))
        {
            List<(string Value, long N)> rows = [];
            int all = 0;
            string label = "";
            TileSpec? spec = null;
            string title = w.Title;
            if (w.Slot(s.Slot).FirstOrDefault(w.MayShow) is { } field)
            {
                MeasurePage page = await measures.TopAsync(new MeasureFilter(w.Id, field, "", c.R.Days.From, c.R.Days.To.AddDays(1)), "n", true, 1, Top, ct);
                rows = [.. page.Items.Select(t => (t.Value, t.N))];
                (all, label) = (page.Total, w.Field(field).Label);
                title = $"{w.Title} by {ReportWords.Lower(label)}";
                spec = new TileSpec { Kind = TileKind.Measures, Title = Title(title), Workflow = w.Id, Dimension = field, Agg = TileAgg.N, From = c.R.Days.Start, To = c.R.Days.End, Limit = Top };
            }
            else if ((await categories.TopAsync(new CategoryFilter(null, w.Id, null, c.R.Days.Start, c.R.Days.End), 1, 1, ct)).Items is [var first, ..])
            {
                // No such slot: the workflow's own categories say what its rows are about.
                CategoryPage page = await categories.TopAsync(new CategoryFilter(null, w.Id, first.Name, c.R.Days.Start, c.R.Days.End), 1, Top, ct);
                rows = [.. page.Items.Select(t => (t.Value, t.Matched))];
                (all, label) = (page.Total, RuleDisplay.Words(first.Name));
                title = $"{w.Title} by {ReportWords.Lower(label)}";
                spec = new TileSpec { Kind = TileKind.Categories, Title = Title(title), Workflow = w.Id, Category = first.Name, From = c.R.Days.Start, To = c.R.Days.End, Limit = Top };
            }
            if (rows.Count == 0) continue;
            string Name(string v) => v.Length == 0 ? "(empty)" : Plain(v);
            blocks.Add(Heading(title, 2));
            blocks.Add(Paragraph(rows.Count == 1 ? $"All {Count(rows[0].N)} are **{Name(rows[0].Value)}**."
                : $"**{Name(rows[0].Value)}** is the most common with {Count(rows[0].N)}"
                + $", then {string.Join(" and ", rows.Skip(1).Take(2).Select(r => $"{Name(r.Value)} ({Count(r.N)})"))}."
                + (all > rows.Count ? $" The chart shows the {rows.Count} most common of {Count(all)}." : "")));
            blocks.Add(Chart(Title(title), spec, "bars", [.. rows.Select(r => Name(r.Value))], [new ChartNumbersSeries(w.Title, [.. rows.Select(r => (double?)r.N)])], c.R.At));
        }
        return blocks;
    }

    // Coverage

    private async Task<string> CoverageTextAsync(Context c, RecipeSection s, CancellationToken ct)
    {
        BuildRequest r = c.R;
        DateOnly[] missing = [.. ReportMath.EachDay(r.Days.From, r.Days.To).Where(d => !c.DataDays.Contains(d))];
        string text = missing.Length == 0
            ? r.Days.Days == 1 ? "There is data for this day." : $"There is data on all {r.Days.Days} days."
            : $"**There is data on {c.DataDays.Count} of the {r.Days.Days} days.** Missing: {Days(ReportMath.Spans(missing))}. Totals cover only the days with data.";
        if (c.DataDaysBefore.Count > 0 && c.DataDaysBefore.Count < r.Before.Days)
        {
            text += $"\n{Capital(r.BeforeWords)} has data on {c.DataDaysBefore.Count} of its {r.Before.Days} days. Changes compare the average day, not the totals.";
        }
        var empty = new List<string>();
        foreach (ReportWorkflow w in r.Workspace.WithRows)
        {
            if (await MatchedAsync([w], r.Days, ct) == 0) empty.Add(Plain(w.Title));
        }
        if (empty.Count > 0)
        {
            text += $"\nNothing was recorded for {string.Join(", ", empty)}. Either it did not happen, or its data did not arrive.";
        }
        if (!s.Sources) return text;
        HashSet<string> now = await SourcesAsync(r.Workspace.Ids, r.Days, ct);
        string[] silent = [.. (await SourcesAsync(r.Workspace.Ids, r.Before, ct)).Except(now, StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        text += $"\n{Count(now.Count)} {Plural(now.Count, ReportWords.Lower(r.Workspace.EntityLabel), Many(r.Workspace.EntityLabel))} sent something.";
        if (silent.Length > 0)
        {
            text += $"\n**{Count(silent.Length)} sent nothing now, but did in {r.BeforeWords}:** {string.Join(", ", silent.Take(MaxNamedSources).Select(Plain))}"
                + (silent.Length > MaxNamedSources ? $" and {Count(silent.Length - MaxNamedSources)} more" : "")
                + ". Either nothing happened there, or their files did not arrive.";
        }
        return text;
    }

    private async Task<HashSet<string>> SourcesAsync(IReadOnlyList<string> workflows, ReportSpanDays d, CancellationToken ct)
    {
        string[] ids = [.. workflows];
        DateTimeOffset from = d.Start, to = d.End;
        return [.. await db.Database.SqlQuery<string>($"""
            SELECT terminal AS "Value" FROM run_summaries
            WHERE workflow = ANY({ids}) AND terminal IS NOT NULL AND matched > 0 AND last_ts >= {from} AND first_ts < {to}
            UNION
            SELECT terminal FROM run_rule_summaries WHERE workflow = ANY({ids}) AND last_ts >= {from} AND first_ts < {to}
            """).ToListAsync(ct)];
    }

    // Blocks

    private static string Csv(IEnumerable<ReportWorkflow> workflows) => string.Join(',', workflows.Select(w => w.Id));

    private static string Capital(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    private static string Label(string s) => Cut(Capital(Plain(s)), 80);

    private static string Title(string s) => Cut(Plain(s), 80);

    private static string? Short(string? s) => string.IsNullOrWhiteSpace(s) ? null : Cut(s.Trim(), 120);

    private static string Cut(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    private static string Named(string heading, ReportWorkspace w) => heading
        .Replace("{entities}", Many(w.EntityLabel), StringComparison.Ordinal)
        .Replace("{entity}", ReportWords.Lower(w.EntityLabel), StringComparison.Ordinal);

    private static ReportBlock Heading(string text, int level) => new() { Type = "heading", Text = Cut(Capital(Plain(text)), 200), Level = level };

    private static ReportBlock Paragraph(string text) => new() { Type = "text", Text = text };

    private static ReportBlock Chart(string title, TileSpec? spec, string shape, IReadOnlyList<string> labels, IReadOnlyList<ChartNumbersSeries> series, DateTimeOffset at) => new()
    {
        Type = "chart",
        Title = Title(title),
        Spec = spec,
        Snapshot = JsonSerializer.SerializeToElement(new ChartNumbers(shape, labels, series, at), Json),
    };

    private static List<ReportBlock> Numbered(IEnumerable<ReportBlock> blocks) =>
        [.. blocks.Select((b, i) => b with { Id = "a" + (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) })];
}
