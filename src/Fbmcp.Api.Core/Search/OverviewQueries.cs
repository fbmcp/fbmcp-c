// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Api.Core.Rules;
using Fbmcp.Api.Core.Settings;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.Core.Search;

internal sealed record OverviewDay(DateOnly Day, long Matched);

internal sealed record OverviewTerminal(string Terminal, long Count);

/// <summary>
/// One rule's cases in one window. <c>Failures</c> are the ones its display calls bad and <c>BadMs</c> how long they lasted
/// together; <c>Timed</c> the cases with a duration.
/// </summary>
internal sealed record OverviewRuleWindow(long Count, long Completed, long Failures, long Failed, long Timed, long? P95, long BadMs);

internal sealed record OverviewRule(string Rule, string? Kind, OverviewRuleWindow Last24h, OverviewRuleWindow Baseline, RuleDisplay Display);

internal sealed record OverviewWorkflow(
    string Workflow, string? Description, IReadOnlyList<OverviewDay> Days, DateTimeOffset? LastTs, long Last24h,
    IReadOnlyList<OverviewTerminal> Terminals24h, IReadOnlyList<OverviewTerminal> TerminalBaseline, IReadOnlyList<OverviewRule> Rules,
    string? Thresholds);

internal sealed record Overview(DateTimeOffset At, int BaselineDays, IReadOnlyList<OverviewWorkflow> Workflows);

/// <summary>
/// Every workflow's Overview numbers in one answer (docs/features/overview.md): the last 24 hours against the baseline
/// days (the whole UTC days before today), per terminal and per rule. The portal compares them; the thresholds stay there.
/// The queries are the ones behind /summaries/totals, /rows/histogram and /rules/totals, run in this process.
/// </summary>
internal sealed class OverviewQueries(FbmcpDbContext db, SummaryQueries summaries, RowHistogramService histograms, RuleQueries rules, DetectionSettingsService settings)
{
    private const int MaxTerminals = 20;

    public async Task<Overview> LoadAsync(DateTimeOffset at, string? only, CancellationToken ct)
    {
        at = at.ToUniversalTime();
        int baselineDays = (int)(await settings.EffectiveAsync(ct))[DetectionSettingsService.BaselineDays];
        DateTimeOffset today = new(at.Year, at.Month, at.Day, 0, 0, 0, TimeSpan.Zero);
        DateTimeOffset baseFrom = today.AddDays(-baselineDays), dayFrom = at.AddDays(-1);

        List<Workflow> workflows = await db.Workflows.AsNoTracking().Where(w => w.LatestRevision > 0 && (only == null || w.Id == only)).OrderBy(w => w.Id).ToListAsync(ct);
        // Two requests' worth for all workflows, not one per workflow.
        IReadOnlyList<SummaryTotal> days = await summaries.TotalsAsync(
            new SummaryFilter(null, only, null, null, baseFrom, at), false, true, ct, byWorkflow: true);
        IReadOnlyList<SummaryTotal> terminalBase = await summaries.TotalsAsync(
            new SummaryFilter(null, only, null, null, baseFrom, today), true, false, ct, byWorkflow: true);
        ILookup<string, RuleInfo> configured = (await rules.ListAsync(only, ct)).Where(r => r.InConfig).ToLookup(r => r.Workflow);

        var result = new List<OverviewWorkflow>();
        foreach (Workflow w in workflows)
        {
            RowHistogram h = await histograms.CountAsync(
                new RowFilter { Workflow = w.Id, From = dayFrom, To = at }, 1, HistogramSplit.Terminal, MaxTerminals, ct);
            List<OverviewRule> ruleNumbers = [];
            RuleInfo[] infos = [.. configured[w.Id]];
            if (infos.Length > 0) ruleNumbers = await RulesAsync(w.Id, infos, baseFrom, today, dayFrom, at, ct);

            SummaryTotal[] mine = [.. days.Where(d => d.Workflow == w.Id)];
            result.Add(new OverviewWorkflow(
                w.Id, w.Description,
                [.. mine.Where(d => d.Day is { } day && day < DateOnly.FromDateTime(today.UtcDateTime))
                    .OrderBy(d => d.Day).Select(d => new OverviewDay(d.Day!.Value, d.Matched))],
                mine.Max(d => d.LastTs), h.Total,
                [.. h.Series.Where(s => s.Key is not null).Select(s => new OverviewTerminal(s.Key!, s.Total)).OrderByDescending(t => t.Count)],
                [.. terminalBase.Where(t => t.Workflow == w.Id && t.Terminal is not null).Select(t => new OverviewTerminal(t.Terminal!, t.Matched))],
                ruleNumbers, w.Thresholds));
        }
        return new Overview(at, baselineDays, result);
    }

    private async Task<List<OverviewRule>> RulesAsync(
        string workflow, RuleInfo[] infos, DateTimeOffset baseFrom, DateTimeOffset baseTo, DateTimeOffset dayFrom, DateTimeOffset dayTo, CancellationToken ct)
    {
        RuleFilter F(DateTimeOffset from, DateTimeOffset to) => new(workflow, null, null, null, null, from, to);
        IReadOnlyList<RuleTotal> dayPlain = await rules.TotalsAsync(F(dayFrom, dayTo), false, false, false, ct);
        IReadOnlyList<RuleTotal> dayOut = await rules.TotalsAsync(F(dayFrom, dayTo), false, false, true, ct);
        IReadOnlyList<RuleTotal> basePlain = await rules.TotalsAsync(F(baseFrom, baseTo), false, false, false, ct);
        IReadOnlyList<RuleTotal> baseOut = await rules.TotalsAsync(F(baseFrom, baseTo), false, false, true, ct);
        return [.. dayPlain.Concat(basePlain).Select(t => t.Rule).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
            .Where(name => infos.Any(i => i.Name == name))
            .Select(name => new OverviewRule(name, infos.First(i => i.Name == name).Kind,
                Window(name, dayPlain, dayOut), Window(name, basePlain, baseOut), infos.First(i => i.Name == name).Display))];
    }

    private static OverviewRuleWindow Window(string name, IReadOnlyList<RuleTotal> plain, IReadOnlyList<RuleTotal> byOutcome)
    {
        RuleTotal? p = plain.FirstOrDefault(t => t.Rule == name);
        long Of(string outcome) => byOutcome.Where(t => t.Rule == name && t.Outcome == outcome).Sum(t => t.Count);
        RuleTotal[] bad = [.. byOutcome.Where(t => t.Rule == name && t.IsBad)];
        return new OverviewRuleWindow(p?.Count ?? 0, Of(RuleOutcomes.Completed), bad.Sum(t => t.Count),
            bad.Where(t => t.Outcome == RuleOutcomes.Failed).Sum(t => t.Count), p?.Durations.Count ?? 0, p?.Durations.P95, bad.Sum(t => t.TotalMs));
    }
}
