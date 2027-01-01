// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Fbmcp.Api.Core.Assistant;

/// <summary>An answer that is about to be written.</summary>
/// <param name="Tokens">What it may cost at most.</param>
/// <param name="DailyTokens">The most the user may use in a UTC day; 0: only the installation's month counts.</param>
internal sealed record AssistantReservationInput(string? UserId, string? UserName, string? Model, long Tokens, long DailyTokens);

/// <summary>What an answer did use.</summary>
internal sealed record AssistantSettlement(long InputTokens, long OutputTokens);

/// <summary>Whether an answer may begin.</summary>
/// <param name="Id">What to settle later; null: it may not begin.</param>
/// <param name="Reached">Which limit is used up: <c>day</c> or <c>month</c>; null: neither.</param>
/// <param name="UserToday">What the user used today before this answer.</param>
internal sealed record AssistantReservationResult(Guid? Id, string? Reached, long UserToday);

/// <summary>One user's use of one model on one UTC day.</summary>
internal sealed record AssistantUsageRow(string Day, string UserId, string UserName, string Model, int Questions, long InputTokens, long OutputTokens);

/// <summary>The installation's month.</summary>
/// <param name="ReservedTokens">Part of the used tokens: set aside for answers that are being written, or were never counted.</param>
internal sealed record AssistantBudget(long MonthlyTokens, long UsedTokens, long ReservedTokens, string UpdatedBy, DateTimeOffset? UpdatedAt);

/// <summary>
/// How many questions and tokens each user asked of the AI assistant, per model and UTC day, and the two limits on them:
/// each user's day and the installation's month. Every copy of fbmcp-assist reserves here before it asks a model, so the
/// limits hold across all of them. Names and counts only, never questions or answers.
/// </summary>
internal sealed class AssistantUsageService(FbmcpDbContext db, TimeProvider time)
{
    public const int KeepDays = 90;

    /// <summary>The month's budget until an admin changes it.</summary>
    public const long DefaultMonthlyTokens = 50_000_000;

    /// <summary>There is always a budget. This is the largest.</summary>
    public const long MaxMonthlyTokens = 1_000_000_000_000;

    private DateOnly Today => DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);

    /// <summary>
    /// Sets tokens aside for one answer. It may begin while the limits are not used up yet, with everything that is set
    /// aside counted as used. Reservations wait for each other, so two answers never both take the last tokens.
    /// </summary>
    public async Task<AssistantReservationResult> ReserveAsync(AssistantReservationInput r, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(r);
        DateOnly today = Today;
        DateOnly oldest = today.AddDays(-KeepDays + 1);
        await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({"assistant-budget"}, 0))", ct);
        await db.AssistantUsage.Where(x => x.Day < oldest).ExecuteDeleteAsync(ct);
        await db.AssistantReservations.Where(x => x.Day < oldest).ExecuteDeleteAsync(ct);

        // What is set aside is read first, here and in the month: an answer that settles in between counts twice, not never.
        long day = await db.AssistantReservations.Where(x => x.Day == today && x.UserId == r.UserId).SumAsync(x => x.Tokens, ct);
        day += await db.AssistantUsage.Where(x => x.Day == today && x.UserId == r.UserId).SumAsync(x => x.InputTokens + x.OutputTokens, ct);
        AssistantBudget month = await BudgetAsync(ct);
        string? reached = r.DailyTokens > 0 && day >= r.DailyTokens ? "day" : month.UsedTokens >= month.MonthlyTokens ? "month" : null;
        Guid? id = null;
        if (reached is null)
        {
            var row = new AssistantReservation
            {
                Id = Guid.CreateVersion7(),
                Day = today,
                UserId = r.UserId!,
                UserName = Short(string.IsNullOrEmpty(r.UserName) ? r.UserId! : r.UserName),
                Model = Short(r.Model!),
                Tokens = r.Tokens,
            };
            db.AssistantReservations.Add(row);
            await db.SaveChangesAsync(ct);
            id = row.Id;
        }
        await tx.CommitAsync(ct);
        return new AssistantReservationResult(id, reached, day);
    }

    /// <summary>
    /// Replaces a reservation by what the answer used. False: there is no such reservation, or it was settled before; so
    /// a call that is sent twice counts once.
    /// </summary>
    public async Task<bool> SettleAsync(Guid id, AssistantSettlement used, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(used);
        long input = Math.Max(0, used.InputTokens), output = Math.Max(0, used.OutputTokens);
        return await db.Database.ExecuteSqlAsync($"""
            WITH done AS (DELETE FROM assistant_reservations WHERE id = {id} RETURNING day, user_id, model, user_name)
            INSERT INTO assistant_usage AS a (day, user_id, model, user_name, questions, input_tokens, output_tokens)
            SELECT day, user_id, model, user_name, 1, {input}, {output} FROM done
            ON CONFLICT (day, user_id, model) DO UPDATE SET user_name = excluded.user_name, questions = a.questions + 1,
                input_tokens = a.input_tokens + excluded.input_tokens, output_tokens = a.output_tokens + excluded.output_tokens
            """, ct) > 0;
    }

    /// <summary>The month's budget and what is gone of it. The month is a UTC one, as the days are.</summary>
    public async Task<AssistantBudget> BudgetAsync(CancellationToken ct)
    {
        DateOnly today = Today;
        DateOnly first = today.AddDays(1 - today.Day);
        AssistantBudgetRow? row = await db.AssistantBudget.AsNoTracking().FirstOrDefaultAsync(ct);
        long reserved = await db.AssistantReservations.Where(x => x.Day >= first).SumAsync(x => x.Tokens, ct);
        long counted = await db.AssistantUsage.Where(x => x.Day >= first).SumAsync(x => x.InputTokens + x.OutputTokens, ct);
        return new AssistantBudget(row?.MonthlyTokens ?? DefaultMonthlyTokens, counted + reserved, reserved, row?.UpdatedBy ?? "", row?.UpdatedAt);
    }

    /// <summary>Changes the month's budget, from now on. 0 pauses every answer.</summary>
    public async Task<AssistantBudget> SetBudgetAsync(long monthlyTokens, string by, CancellationToken ct)
    {
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO assistant_budget (id, monthly_tokens, updated_by, updated_at) VALUES (1, {monthlyTokens}, {Short(by)}, {time.GetUtcNow()})
            ON CONFLICT (id) DO UPDATE SET monthly_tokens = excluded.monthly_tokens, updated_by = excluded.updated_by, updated_at = excluded.updated_at
            """, ct);
        return await BudgetAsync(ct);
    }

    /// <summary>The last <paramref name="days"/> days, newest first, then by user and model.</summary>
    public async Task<IReadOnlyList<AssistantUsageRow>> RecentAsync(int days, CancellationToken ct)
    {
        DateOnly from = Today.AddDays(-Math.Clamp(days, 1, KeepDays) + 1);
        List<AssistantUsage> rows = await db.AssistantUsage.AsNoTracking().Where(x => x.Day >= from)
            .OrderByDescending(x => x.Day).ThenBy(x => x.UserName).ThenBy(x => x.Model).ToListAsync(ct);
        return [.. rows.Select(x => new AssistantUsageRow(
            x.Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), x.UserId, x.UserName, x.Model, x.Questions, x.InputTokens, x.OutputTokens))];
    }

    private static string Short(string text) => text.Length > 256 ? text[..256] : text;
}
