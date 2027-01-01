// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Api.Core.Portal;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.Core.Assistant;

/// <summary>A rating of one answer, as a user sends it.</summary>
internal sealed record AssistantFeedbackInput(string? Rating, string? Preset, string? Model, string? Question, string? Answer, string? Comment);

/// <summary>A stored rating, as admins read it.</summary>
internal sealed record AssistantFeedbackEntry(
    Guid Id, DateTimeOffset CreatedAt, string UserName, string Rating, string? Preset, string? Model, string Question, string Answer, string? Comment);

/// <summary>A page of ratings, newest first, with the counts of the filtered set.</summary>
internal sealed record AssistantFeedbackPage(IReadOnlyList<AssistantFeedbackEntry> Items, int Total, int Up, int Down);

/// <summary>
/// Thumbs up or down on assistant answers. Users add them; admins read them to see which
/// questions fail and improve the vertical's prompt. The newest 5,000 are kept.
/// </summary>
internal sealed class AssistantFeedbackService(FbmcpDbContext db, TimeProvider time)
{
    public const int Keep = 5000;
    public const int PageSize = 25;

    /// <summary>Checks a rating and returns it trimmed to the stored lengths. Errors are keyed by field.</summary>
    public static AssistantFeedbackInput Check(AssistantFeedbackInput? f, Dictionary<string, string[]> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        if (f is null)
        {
            errors[""] = ["a rating"];
            return new AssistantFeedbackInput(null, null, null, null, null, null);
        }
        if (f.Rating is not ("up" or "down")) errors["rating"] = ["\"up\" or \"down\""];
        string? preset = string.IsNullOrWhiteSpace(f.Preset) ? null : f.Preset.Trim();
        if (preset is not null && !AssistantPresets.IsKnown(preset)) errors["preset"] = [$"one of {string.Join(", ", AssistantPresets.All)}, or leave it out"];
        string question = Cut(f.Question, 2000);
        if (question.Length == 0) errors["question"] = ["the question that was answered"];
        string? comment = Cut(f.Comment, 1000) is { Length: > 0 } c ? c : null;
        string? model = Cut(f.Model, 128) is { Length: > 0 } m ? m : null;
        return new AssistantFeedbackInput(f.Rating, preset, model, question, Cut(f.Answer, 4000), comment);
    }

    public async Task AddAsync(PortalUser user, AssistantFeedbackInput f, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(f);
        DateTimeOffset now = time.GetUtcNow();
        db.AssistantFeedback.Add(new AssistantFeedback
        {
            Id = Guid.CreateVersion7(now),
            UserId = user.Id,
            UserName = user.Name.Length > 256 ? user.Name[..256] : user.Name,
            Rating = f.Rating!,
            Preset = f.Preset,
            Model = f.Model,
            Question = f.Question!,
            Answer = f.Answer ?? "",
            Comment = f.Comment,
            CreatedAt = now,
        });
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Keeps the newest ratings only: this is a tool to improve prompts, not an archive. The maintenance job calls it.</summary>
    public async Task TrimAsync(CancellationToken ct)
    {
        DateTimeOffset? cut = await db.AssistantFeedback.OrderByDescending(x => x.CreatedAt).Skip(Keep).Select(x => (DateTimeOffset?)x.CreatedAt).FirstOrDefaultAsync(ct);
        if (cut is not null) await db.AssistantFeedback.Where(x => x.CreatedAt <= cut).ExecuteDeleteAsync(ct);
    }

    /// <summary>One page (from 1) of ratings, newest first, filtered by rating and vertical.</summary>
    public async Task<AssistantFeedbackPage> ListAsync(string? rating, string? preset, int page, CancellationToken ct)
    {
        IQueryable<AssistantFeedback> q = db.AssistantFeedback.AsNoTracking();
        if (preset is not null) q = q.Where(x => x.Preset == preset);
        int up = await q.CountAsync(x => x.Rating == "up", ct);
        int down = await q.CountAsync(x => x.Rating == "down", ct);
        if (rating is not null) q = q.Where(x => x.Rating == rating);
        int total = rating switch { "up" => up, "down" => down, _ => up + down };
        List<AssistantFeedbackEntry> items = await q.OrderByDescending(x => x.CreatedAt)
            .Skip((Math.Max(page, 1) - 1) * PageSize).Take(PageSize)
            .Select(x => new AssistantFeedbackEntry(x.Id, x.CreatedAt, x.UserName, x.Rating, x.Preset, x.Model, x.Question, x.Answer, x.Comment))
            .ToListAsync(ct);
        return new AssistantFeedbackPage(items, total, up, down);
    }

    private static string Cut(string? s, int max)
    {
        string t = (s ?? "").Trim();
        return t.Length <= max ? t : t[..max];
    }
}
