// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Fbmcp.Api.Core.Assistant;
using Fbmcp.Api.Core.Configs;
using Fbmcp.Api.Core.ReportDocuments;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Fbmcp.Api.Core.AutoReports;

/// <summary>A schedule as the portal shows it: its settings, and the days its next report covers when made now.</summary>
internal sealed record ReportScheduleModel(
    string Preset, string Workspace, string Cadence, bool Enabled, bool UseAi, string UpdatedBy, DateTimeOffset? UpdatedAt, DateTimeOffset? NewestData);

/// <summary>How "make this report" ended.</summary>
internal enum ProduceOutcome
{
    Made,
    UnknownWorkspace,

    /// <summary>The period is not over yet.</summary>
    NotOver,

    /// <summary>The period has no data.</summary>
    NoData,

    /// <summary>Someone else made it at the same moment.</summary>
    Busy,
}

/// <summary>
/// Schedules, makes and keeps the automatic reports (docs/features/automatic-reports.md). A report is stored as a final
/// report that everyone may read; its AI summary is added afterwards, so it never waits for a model.
/// </summary>
internal sealed class AutoReportService(
    FbmcpDbContext db, Datasets datasets, ReportBuilder builder, ReportSummaryClient ai, AssistantPromptService prompts,
    TimeProvider time, IOptions<AutoReportOptions> options)
{
    public const string OwnerId = "system";
    public const string OwnerName = "Automatic";
    public const int MaxAiAttempts = 2;

    /// <summary>What the model gets of a report, in characters.</summary>
    private const int MaxFacts = 12_000;

    /// <summary>Weekly on, daily and monthly off, AI when it is available.</summary>
    private static ReportSchedule Default(ReportWorkspace w, string cadence) => new()
    {
        Preset = w.Preset, Workspace = w.Title, Cadence = cadence, Enabled = cadence == Cadences.Weekly, UseAi = true,
    };

    /// <summary>The workspaces that can have reports: those of a vertical with a recipe.</summary>
    public async Task<IReadOnlyList<ReportWorkspace>> WorkspacesAsync(CancellationToken ct) =>
        [.. ReportWorkspace.Of(await datasets.OfAsync(null, ct)).Where(w => ReportRecipe.Shipped.ContainsKey(w.Preset) && w.Title.Length <= 256)];

    public async Task<IReadOnlyList<ReportScheduleModel>> SchedulesAsync(CancellationToken ct)
    {
        List<ReportSchedule> rows = await db.ReportSchedules.AsNoTracking().ToListAsync(ct);
        var all = new List<ReportScheduleModel>();
        foreach (ReportWorkspace w in await WorkspacesAsync(ct))
        {
            DateTimeOffset? newest = await builder.NewestAsync(w.Ids, time.GetUtcNow(), ct);
            all.AddRange(Cadences.All.Select(c => Model(rows.FirstOrDefault(r => Is(r, w, c)) ?? Default(w, c), newest)));
        }
        return all;
    }

    /// <summary>Changes a schedule's settings; null when there is no such workspace.</summary>
    public async Task<ReportScheduleModel?> SaveScheduleAsync(string preset, string workspace, string cadence, bool enabled, bool useAi, string userName, CancellationToken ct)
    {
        if (await FindAsync(preset, workspace, ct) is not { } w) return null;
        ReportSchedule row = await RowAsync(w, cadence, ct);
        (row.Enabled, row.UseAi, row.UpdatedBy, row.UpdatedAt) = (enabled, useAi, userName.Length > 256 ? userName[..256] : userName, time.GetUtcNow());
        await db.SaveChangesAsync(ct);
        return Model(row, await builder.NewestAsync(w.Ids, time.GetUtcNow(), ct));
    }

    /// <summary>Makes the report of the period that holds <paramref name="day"/> now, in place of one made before. Without a day: the last period with data that is over.</summary>
    public async Task<(ProduceOutcome Outcome, ReportDocumentModel? Report)> ProduceAsync(string preset, string workspace, string cadence, DateOnly? day, CancellationToken ct)
    {
        if (await FindAsync(preset, workspace, ct) is not { } w) return (ProduceOutcome.UnknownWorkspace, null);
        DateTimeOffset now = time.GetUtcNow();
        ReportSpanDays days;
        if (day is { } d)
        {
            days = ReportCalendar.PeriodOf(d, cadence);
            if (days.End > now) return (ProduceOutcome.NotOver, null);
        }
        else
        {
            if (await builder.NewestAsync(w.Ids, now, ct) is not { } newest) return (ProduceOutcome.NoData, null);
            days = ReportCalendar.PeriodOf(DateOnly.FromDateTime(newest.UtcDateTime), cadence);
            if (days.End > now) days = ReportCalendar.Before(days, cadence);
        }
        ReportSchedule row = await RowAsync(w, cadence, ct);
        if (await MakeAsync(w, row, new DueReport(days, false), null, ct) is not { } made) return (ProduceOutcome.NoData, null);
        return await SaveAsync(ct) ? (ProduceOutcome.Made, ReportDocumentService.From(made)) : (ProduceOutcome.Busy, null);
    }

    /// <summary>
    /// Makes one schedule's report when it is due. <paramref name="waitingSince"/> is when it first waited for running
    /// imports; the answer says since when it waits now, or null when it does not.
    /// </summary>
    public async Task<(ReportDocument? Made, DateTimeOffset? WaitingSince)> RunDueAsync(
        ReportWorkspace w, string cadence, DateTimeOffset? newest, DateTimeOffset? waitingSince, CancellationToken ct)
    {
        ReportSchedule? stored = await db.ReportSchedules.AsNoTracking().FirstOrDefaultAsync(r => r.Preset == w.Preset && r.Workspace == w.Title && r.Cadence == cadence, ct);
        ReportSchedule s = stored ?? Default(w, cadence);
        if (!s.Enabled) return (null, null);
        DateTimeOffset now = time.GetUtcNow();
        LastMade? last = s.LastFrom is { } from ? new LastMade(from, s.LastAt ?? default, s.LastNoData) : null;
        if (ReportCalendar.Due(cadence, newest, now, TimeSpan.FromHours(options.Value.GraceHours), last) is not { } due) return (null, null);

        TimeSpan maxWait = TimeSpan.FromHours(options.Value.MaxWaitHours);
        if (await IsImportingAsync(w.Ids, now - maxWait, ct) && now - (waitingSince ?? now) < maxWait) return (null, waitingSince ?? now);

        ReportSchedule row = await RowAsync(w, cadence, ct);
        ReportDocument? made = await MakeAsync(w, row, due, newest, ct);
        return (await SaveAsync(ct) ? made : null, null);
    }

    /// <summary>Marks the reports whose days got data after their numbers were read. Returns how many.</summary>
    public Task<int> MarkNewerDataAsync(CancellationToken ct) => db.Database.ExecuteSqlAsync($"""
        UPDATE report_documents d SET newer_data = true
        WHERE d.cadence IS NOT NULL AND NOT d.newer_data AND (
            EXISTS (SELECT 1 FROM run_summaries s WHERE s.workflow = ANY(d.workflows) AND s.received_at > d.produced_at
                    AND s.matched > 0 AND s.last_ts >= d."from" AND s.first_ts < d."to")
            OR EXISTS (SELECT 1 FROM run_rule_summaries r WHERE r.workflow = ANY(d.workflows) AND r.received_at > d.produced_at
                    AND r.last_ts >= d."from" AND r.first_ts < d."to")
            OR EXISTS (SELECT 1 FROM run_measures m WHERE m.workflow = ANY(d.workflows) AND m.received_at > d.produced_at
                    AND m.day >= to_char(d."from" AT TIME ZONE 'UTC', 'YYYY-MM-DD') AND m.day < to_char(d."to" AT TIME ZONE 'UTC', 'YYYY-MM-DD')))
        """, ct);

    /// <summary>Deletes all but the newest reports of each schedule. Returns how many.</summary>
    public async Task<int> TrimAsync(CancellationToken ct)
    {
        int keep = options.Value.Keep;
        return keep <= 0 ? 0 : await db.Database.ExecuteSqlAsync($"""
            DELETE FROM report_documents WHERE id IN (
                SELECT id FROM (
                    SELECT id, row_number() OVER (PARTITION BY preset, workspace, cadence ORDER BY "from" DESC) AS n
                    FROM report_documents WHERE cadence IS NOT NULL) x
                WHERE n > {keep})
            """, ct);
    }

    public async Task<IReadOnlyList<Guid>> WaitingForAiAsync(CancellationToken ct) =>
        await db.ReportDocuments.AsNoTracking().Where(r => r.Cadence != null && r.AiState == ReportAiStates.Pending)
            .OrderByDescending(r => r.From).Select(r => r.Id).ToListAsync(ct);

    /// <summary>Adds the AI summary to a report, or keeps why there is none. The calculated part never changes.</summary>
    public async Task<string?> AddAiAsync(Guid id, CancellationToken ct)
    {
        if (await db.ReportDocuments.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id && r.AiState == ReportAiStates.Pending, ct) is not { } r) return null;
        List<ReportBlock> blocks = JsonSerializer.Deserialize<List<ReportBlock>>(r.Blocks, ReportDocumentService.Json) ?? [];
        string preset = r.Preset ?? "";
        string notes = (await prompts.GetAsync(preset, ct)).Instructions;
        ReportSummaryAnswer a = await ai.WriteAsync(preset, r.Title, ReportWords.Facts(blocks, MaxFacts), notes, ct);

        int attempts = r.AiAttempts + 1;
        string state = a.State == ReportAiStates.Failed && attempts < MaxAiAttempts ? ReportAiStates.Pending : a.State;
        if (a.Text is { } text)
        {
            // Under the calculated summary, which stays as it is.
            int at = blocks.FindIndex(b => b.Type == "text") + 1;
            blocks.Insert(at, new ReportBlock { Id = "ai1", Type = "text", Text = text, Ai = true, Sources = ["This report's own numbers"] });
        }
        string json = JsonSerializer.Serialize(blocks, ReportDocumentService.Json);
        DateTimeOffset now = time.GetUtcNow();
        // Only when it is still the report the model read: it may have been made again meanwhile.
        int saved = await db.ReportDocuments.Where(x => x.Id == id && x.Version == r.Version).ExecuteUpdateAsync(x => x
            .SetProperty(d => d.Blocks, json).SetProperty(d => d.AiState, state).SetProperty(d => d.AiNote, a.Note)
            .SetProperty(d => d.AiAttempts, attempts).SetProperty(d => d.Version, d => d.Version + 1).SetProperty(d => d.UpdatedAt, now), ct);
        return saved > 0 ? state : null;
    }

    // Making a report

    /// <summary>Builds the report and puts it, and the schedule's progress, into the context. Null when its days have no data.</summary>
    private async Task<ReportDocument?> MakeAsync(ReportWorkspace w, ReportSchedule row, DueReport due, DateTimeOffset? newest, CancellationToken ct)
    {
        DateTimeOffset now = time.GetUtcNow();
        ReportSpanDays days = due.Days;
        IReadOnlyList<ReportBlock>? blocks = due.NoData
            ? ReportBuilder.NoData(w, days, newest ?? now)
            : await builder.BuildAsync(new BuildRequest(w, ReportRecipe.Shipped[w.Preset], days, ReportCalendar.ComparedWith(days, row.Cadence),
                ReportCalendar.ComparedWords(row.Cadence), now), ct);
        // Also when there was nothing to report: the same days are not looked at again on every round.
        if (row.LastFrom is null || days.From >= row.LastFrom) (row.LastFrom, row.LastAt, row.LastNoData) = (days.From, now, due.NoData);
        if (blocks is null) return null;

        var errors = new Dictionary<string, string[]>();
        ReportContent content = ReportDocumentService.Check(new ReportInput(TitleOf(w, row.Cadence, days), w.Preset, null, days.Start, days.End, blocks,
            ReportStatus.Final, Dashboards.DashboardVisibility.Everyone), errors);
        if (errors.Count > 0) throw new InvalidOperationException($"the report of {w.Title} is not valid: {string.Join("; ", errors.Select(e => $"{e.Key}: {e.Value[0]}"))}");

        ReportDocument? doc = await db.ReportDocuments.FirstOrDefaultAsync(r => r.Preset == w.Preset && r.Workspace == w.Title && r.Cadence == row.Cadence && r.From == days.Start, ct);
        if (doc is null)
        {
            doc = new ReportDocument { Id = Guid.CreateVersion7(now), OwnerId = OwnerId, CreatedAt = now };
            db.ReportDocuments.Add(doc);
        }
        ReportDocumentService.Apply(doc, OwnerName, content, now);
        doc.FinalizedAt = now;
        (doc.Cadence, doc.Workspace, doc.Workflows, doc.ProducedAt, doc.NoData, doc.NewerData) = (row.Cadence, w.Title, [.. w.Ids], now, due.NoData, false);
        (doc.AiState, doc.AiNote, doc.AiAttempts) = (row.UseAi && !due.NoData ? ReportAiStates.Pending : ReportAiStates.Never, null, 0);
        return doc;
    }

    private static string TitleOf(ReportWorkspace w, string cadence, ReportSpanDays days)
    {
        string end = $": {cadence} report, {days.Words}";
        string name = ReportWords.Plain(w.Title);
        return (name.Length + end.Length <= 120 ? name : name[..(119 - end.Length)] + "…") + end;
    }

    /// <summary>False when another instance or user saved the same report or schedule first.</summary>
    private async Task<bool> SaveAsync(CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            return false;
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return false;
        }
    }

    /// <summary>True while a run of these workflows still sends rows or waits for its repeated rows to be dropped. A run silent since <paramref name="alive"/> has died.</summary>
    private Task<bool> IsImportingAsync(IReadOnlyList<string> workflows, DateTimeOffset alive, CancellationToken ct) =>
        db.Runs.AsNoTracking().AnyAsync(r => workflows.Contains(r.WorkflowId)
            && ((r.FinishedAt == null && (r.LastEventAt ?? r.CreatedAt) > alive) || r.Dedupe == DedupeStates.Pending), ct);

    private async Task<ReportWorkspace?> FindAsync(string preset, string workspace, CancellationToken ct) =>
        (await WorkspacesAsync(ct)).FirstOrDefault(w => w.Preset == preset && w.Title == workspace);

    private async Task<ReportSchedule> RowAsync(ReportWorkspace w, string cadence, CancellationToken ct)
    {
        if (await db.ReportSchedules.FirstOrDefaultAsync(r => r.Preset == w.Preset && r.Workspace == w.Title && r.Cadence == cadence, ct) is { } row) return row;
        row = Default(w, cadence);
        db.ReportSchedules.Add(row);
        return row;
    }

    private static bool Is(ReportSchedule r, ReportWorkspace w, string cadence) => r.Preset == w.Preset && r.Workspace == w.Title && r.Cadence == cadence;

    private static ReportScheduleModel Model(ReportSchedule r, DateTimeOffset? newest) =>
        new(r.Preset, r.Workspace, r.Cadence, r.Enabled, r.UseAi, r.UpdatedBy, r.UpdatedAt, newest);
}
