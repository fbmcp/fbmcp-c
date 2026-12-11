// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.Core.Assistant;

/// <summary>The dashboard verticals the assistant has a prompt for. "general" is for custom dashboards.</summary>
internal static class AssistantPresets
{
    public static readonly IReadOnlyList<string> All = ["monitoring", "schools", "hotels", "financial", "real-estate", "general"];

    public static bool IsKnown(string? preset) => preset is not null && All.Contains(preset, StringComparer.Ordinal);
}

/// <summary>
/// One vertical's added instructions and starter questions. <see cref="Starters"/> is null while the shipped ones apply.
/// Version 0: never saved.
/// </summary>
internal sealed record AssistantPromptDocument(
    string Preset, string Instructions, IReadOnlyList<string>? Starters, int Version, string UpdatedBy, DateTimeOffset? UpdatedAt)
{
    public string ETag => $"\"p{Version}\"";
}

/// <summary>
/// The installation's instructions for the assistant, one per vertical (docs/features/assistant.md). They are added
/// below fbmcp-assist's own rules, which they cannot replace.
/// </summary>
internal sealed class AssistantPromptService(FbmcpDbContext db, TimeProvider time)
{
    public const int MaxInstructions = 2000;
    public const int MaxStarters = 6;
    public const int MaxStarter = 120;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Checks the text and starters and returns them cleaned: line ends made "\n", no other control characters,
    /// starters trimmed and without duplicates. Null starters keep the shipped ones.
    /// </summary>
    public static (string Instructions, IReadOnlyList<string>? Starters) Check(
        string? instructions, IReadOnlyList<string?>? starters, Dictionary<string, string[]> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        string text = new string([.. (instructions ?? "").ReplaceLineEndings("\n").Where(c => c == '\n' || !char.IsControl(c))]).Trim();
        if (text.Length > MaxInstructions) errors["instructions"] = [$"at most {MaxInstructions} characters"];
        if (starters is null) return (text, null);

        List<string> list = [.. starters
            .Select(q => string.Join(' ', (q ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)))
            .Where(q => q.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)];
        if (list.Count > MaxStarters) errors["starters"] = [$"at most {MaxStarters} questions"];
        else if (list.Any(q => q.Length > MaxStarter)) errors["starters"] = [$"each question at most {MaxStarter} characters"];
        return (text, list);
    }

    /// <summary>Every vertical, in a fixed order; a vertical that was never saved has no text and the shipped starters.</summary>
    public async Task<IReadOnlyList<AssistantPromptDocument>> ListAsync(CancellationToken ct)
    {
        Dictionary<string, AssistantPrompt> rows = await db.AssistantPrompts.AsNoTracking().ToDictionaryAsync(r => r.Preset, ct);
        return [.. AssistantPresets.All.Select(p => rows.TryGetValue(p, out AssistantPrompt? r) ? From(r) : Empty(p))];
    }

    public async Task<AssistantPromptDocument> GetAsync(string preset, CancellationToken ct) =>
        await db.AssistantPrompts.AsNoTracking().FirstOrDefaultAsync(r => r.Preset == preset, ct) is { } r ? From(r) : Empty(preset);

    /// <summary>Replaces a vertical's text and starters. With <paramref name="ifMatch"/>, only when it is still the current ETag; otherwise null (stale).</summary>
    public async Task<AssistantPromptDocument?> SaveAsync(
        string preset, string? ifMatch, string instructions, IReadOnlyList<string>? starters, string userName, CancellationToken ct)
    {
        AssistantPrompt? row = await db.AssistantPrompts.FirstOrDefaultAsync(r => r.Preset == preset, ct);
        string current = (row is null ? Empty(preset) : From(row)).ETag;
        if (!string.IsNullOrWhiteSpace(ifMatch) && ifMatch.Trim() != current) return null;
        if (row is null)
        {
            row = new AssistantPrompt { Preset = preset };
            db.AssistantPrompts.Add(row);
        }
        row.Instructions = instructions;
        row.Starters = starters is null ? null : JsonSerializer.Serialize(starters, Json);
        row.UpdatedBy = userName.Length > 256 ? userName[..256] : userName;
        row.UpdatedAt = time.GetUtcNow();
        row.Version++;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // Someone else saved (or created) it in between.
            return null;
        }
        return From(row);
    }

    private static AssistantPromptDocument Empty(string preset) => new(preset, "", null, 0, "", null);

    private static AssistantPromptDocument From(AssistantPrompt r) => new(
        r.Preset, r.Instructions, r.Starters is null ? null : JsonSerializer.Deserialize<List<string>>(r.Starters, Json),
        r.Version, r.UpdatedBy, r.UpdatedAt);
}
