// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Fbmcp.Api.Core.Assistant;
using Fbmcp.Api.Core.Dashboards;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.Core.ReportDocuments;

/// <summary>One KPI of a KPI row: a label, the value as the report shows it, and an optional note.</summary>
internal sealed record ReportKpi(string Label, string Value, string? Note = null);

/// <summary>
/// One block of a report. <see cref="Type"/> says which fields it uses:
/// heading (text, level 1-3), text (text, may be empty; title is a hint of what to write), chart (title, spec, caption in text, snapshot once finalised),
/// table (title, columns, rows), kpis (title, kpis) and pageBreak (nothing).
/// </summary>
internal sealed record ReportBlock
{
    /// <summary>An id the portal picks: 1-64 letters, digits, '_' or '-'.</summary>
    public string Id { get; init; } = "";

    public string Type { get; init; } = "";

    /// <summary>The heading or paragraph text (plain text, **bold** allowed), or a chart's caption.</summary>
    public string? Text { get; init; }

    /// <summary>A heading's level: 1 (section), 2 or 3.</summary>
    public int? Level { get; init; }

    public string? Title { get; init; }

    /// <summary>A chart's tile spec, checked like a dashboard tile's.</summary>
    public TileSpec? Spec { get; init; }

    /// <summary>
    /// A chart's numbers as the portal drew them when the report was finalised. fbmcp-c stores it as it is and never
    /// reads it; at most 256 KB.
    /// </summary>
    public JsonElement? Snapshot { get; init; }

    public IReadOnlyList<string>? Columns { get; init; }
    public IReadOnlyList<IReadOnlyList<string>>? Rows { get; init; }
    public IReadOnlyList<ReportKpi>? Kpis { get; init; }

    /// <summary>True when the assistant wrote the text.</summary>
    public bool? Ai { get; init; }

    /// <summary>For assistant text: the data reads behind its numbers, one line each.</summary>
    public IReadOnlyList<string>? Sources { get; init; }

    /// <summary>For assistant text: the numbers were read again since it was written, so it may no longer match them.</summary>
    public bool? Stale { get; init; }
}

/// <summary>What a report is: still changing, or finalised with its numbers kept.</summary>
internal static class ReportStatus
{
    public const string Draft = "draft";
    public const string Final = "final";
}

/// <summary>A report as stored, with its blocks read back.</summary>
internal sealed record ReportDocumentModel(
    Guid Id, string Title, string? Preset, string? Range, DateTimeOffset? From, DateTimeOffset? To, IReadOnlyList<ReportBlock> Blocks,
    string Status, DateTimeOffset? FinalizedAt, DashboardVisibility Visibility, string OwnerId, string OwnerName, int Version,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public string ETag => $"\"r{Version}\"";
}

/// <summary>A report's fields besides its id, checked.</summary>
internal sealed record ReportContent(
    string Title, string? Preset, string? Range, DateTimeOffset? From, DateTimeOffset? To, IReadOnlyList<ReportBlock> Blocks,
    string Status, DashboardVisibility Visibility);

/// <summary>A report's fields as the portal sends them, before the check.</summary>
internal sealed record ReportInput(
    string? Title, string? Preset, string? Range, DateTimeOffset? From, DateTimeOffset? To, IReadOnlyList<ReportBlock?>? Blocks,
    string? Status, DashboardVisibility? Visibility);

/// <summary>
/// Users' reports (docs/features/report-documents.md). Like dashboards, a report is its owner's; "everyone" lets every
/// signed-in user read it. Export to DOCX and PDF happens in the portal; fbmcp-c only stores the blocks.
/// </summary>
internal sealed partial class ReportDocumentService(FbmcpDbContext db, TimeProvider time)
{
    public const int MaxReports = 100;
    public const int MaxBlocks = 200;
    public const int MaxText = 20_000;
    public const int MaxSnapshot = 256 * 1024;
    public const int MaxTotal = 4 * 1024 * 1024;
    public const int MaxRows = 500;
    public const int MaxColumns = 20;
    public const int MaxCell = 500;
    public const int MaxKpis = 8;
    public const int MaxSources = 50;

    private static readonly string[] Types = ["heading", "text", "chart", "table", "kpis", "pageBreak"];
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
    private const string Everyone = "everyone";

    /// <summary>Checks a report and returns it cleaned. Errors are keyed by field ("blocks[3].spec.range").</summary>
    public static ReportContent Check(ReportInput input, Dictionary<string, string[]> errors)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(errors);
        string title = input.Title?.Trim() ?? "";
        if (title.Length is 0 or > 120) errors["title"] = ["1-120 characters"];
        string? preset = string.IsNullOrWhiteSpace(input.Preset) ? null : input.Preset.Trim();
        if (preset is not null && !AssistantPresets.IsKnown(preset)) errors["preset"] = [$"one of {string.Join(", ", AssistantPresets.All)}, or leave it out"];

        string? range = string.IsNullOrWhiteSpace(input.Range) ? null : input.Range.Trim().ToLowerInvariant();
        bool hasFixed = input.From is not null || input.To is not null;
        if (range is not null && hasFixed) errors["range"] = ["give range, or from and to, not both"];
        else if (range is not null && TileSpecs.RangeError(range) is { } rangeError) errors["range"] = [rangeError];
        else if (hasFixed)
        {
            if (input.From is null) errors["from"] = ["required with to"];
            else if (input.To is null) errors["to"] = ["required with from"];
            else if (input.To <= input.From) errors["to"] = ["must be after from"];
            else if (input.To - input.From > TimeSpan.FromDays(TileSpecs.MaxDays)) errors["to"] = [$"the range may be at most {TileSpecs.MaxDays} days"];
        }

        string status = input.Status ?? ReportStatus.Draft;
        if (status is not (ReportStatus.Draft or ReportStatus.Final)) errors["status"] = ["\"draft\" or \"final\""];

        var blocks = new List<ReportBlock>();
        IReadOnlyList<ReportBlock?> list = input.Blocks ?? [];
        if (list.Count > MaxBlocks) errors["blocks"] = [$"at most {MaxBlocks} blocks"];
        else
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < list.Count; i++)
            {
                if (CheckBlock(list[i], $"blocks[{i}].", ids, errors) is { } b) blocks.Add(b);
            }
            if (errors.Count == 0 && JsonSerializer.SerializeToUtf8Bytes(blocks, Json).Length > MaxTotal)
            {
                errors["blocks"] = [$"the blocks may take at most {MaxTotal / 1024 / 1024} MB"];
            }
        }
        return new ReportContent(title, preset, range, range is null ? input.From : null, range is null ? input.To : null, blocks, status,
            input.Visibility ?? DashboardVisibility.Private);
    }

    private static ReportBlock? CheckBlock(ReportBlock? b, string at, HashSet<string> ids, Dictionary<string, string[]> errors)
    {
        void Error(string field, string message) => errors[at + field] = [message];
        if (b is null)
        {
            errors[at.TrimEnd('.')] = ["a block with an id and a type"];
            return null;
        }
        if (!BlockId().IsMatch(b.Id ?? "")) Error("id", "1-64 letters, digits, '_', '-'");
        else if (!ids.Add(b.Id!)) Error("id", "used by another block");
        if (!Types.Contains(b.Type, StringComparer.Ordinal))
        {
            Error("type", $"one of {string.Join(", ", Types)}");
            return null;
        }
        string? text = Clean(b.Text);
        string? title = string.IsNullOrWhiteSpace(b.Title) ? null : string.Join(' ', b.Title.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (text is { Length: > MaxText }) Error("text", $"at most {MaxText} characters");
        if (title is { Length: > 200 }) Error("title", "at most 200 characters");

        List<string>? sources = b.Sources is null ? null : [.. b.Sources.Select(s => (s ?? "").Trim()).Where(s => s.Length > 0)];
        if (sources is { Count: > MaxSources } || sources?.Any(s => s.Length > 500) == true) Error("sources", $"at most {MaxSources} lines of 500 characters");

        var result = new ReportBlock { Id = b.Id ?? "", Type = b.Type, Ai = b.Ai == true ? true : null, Sources = sources is { Count: > 0 } ? sources : null, Stale = b.Stale == true ? true : null };
        switch (b.Type)
        {
            case "heading":
                if (text is null || text.Length > 200 || text.Contains('\n')) Error("text", "one line of 1-200 characters");
                if (b.Level is not (null or 1 or 2 or 3)) Error("level", "1, 2 or 3");
                return result with { Text = text, Level = b.Level ?? 1 };
            case "text":
                // An empty paragraph is a place to write in (a template's section); its title says what goes there.
                return result with { Text = text ?? "", Title = title };
            case "chart":
                if (b.Spec is null)
                {
                    Error("spec", "the chart's tile spec");
                    return null;
                }
                TileSpec spec = TileSpecs.Check(b.Spec, at + "spec.", errors);
                if (b.Snapshot is { } snap && snap.GetRawText().Length > MaxSnapshot) Error("snapshot", $"at most {MaxSnapshot / 1024} KB");
                return result with { Title = title, Text = text, Spec = spec, Snapshot = b.Snapshot is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } s2 ? s2.Clone() : null };
            case "table":
                List<string> columns = [.. (b.Columns ?? []).Select(c => (c ?? "").Trim())];
                if (columns.Count is 0 or > MaxColumns || columns.Any(c => c.Length > MaxCell)) Error("columns", $"1-{MaxColumns} columns of at most {MaxCell} characters");
                List<IReadOnlyList<string>> rows = [.. (b.Rows ?? []).Select(r => (IReadOnlyList<string>)[.. (r ?? []).Select(c => (c ?? "").Trim())])];
                if (rows.Count > MaxRows) Error("rows", $"at most {MaxRows} rows");
                else if (rows.Any(r => r.Count != columns.Count)) Error("rows", "each row has one cell per column");
                else if (rows.Any(r => r.Any(c => c.Length > MaxCell))) Error("rows", $"cells of at most {MaxCell} characters");
                return result with { Title = title, Text = text, Columns = columns, Rows = rows };
            case "kpis":
                List<ReportKpi> kpis = [.. (b.Kpis ?? []).Where(k => k is not null).Select(k => new ReportKpi((k.Label ?? "").Trim(), (k.Value ?? "").Trim(), string.IsNullOrWhiteSpace(k.Note) ? null : k.Note.Trim()))];
                if (kpis.Count is 0 or > MaxKpis) Error("kpis", $"1-{MaxKpis} values");
                else if (kpis.Any(k => k.Label.Length is 0 or > 80 || k.Value.Length is 0 or > 40 || k.Note is { Length: > 120 })) Error("kpis", "a label (1-80), a value (1-40) and an optional note (120)");
                return result with { Title = title, Kpis = kpis };
            default:
                return result;
        }
    }

    /// <summary>The user's own reports (newest change first), then those shared with everyone.</summary>
    public async Task<IReadOnlyList<ReportDocumentModel>> ListAsync(string userId, CancellationToken ct) =>
        [.. (await db.ReportDocuments.AsNoTracking()
            .Where(r => r.OwnerId == userId || r.Visibility == Everyone)
            .OrderBy(r => r.OwnerId != userId).ThenByDescending(r => r.UpdatedAt)
            .ToListAsync(ct)).Select(From)];

    public async Task<ReportDocumentModel?> GetAsync(Guid id, string userId, CancellationToken ct) =>
        await db.ReportDocuments.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id && (r.OwnerId == userId || r.Visibility == Everyone), ct) is { } r
            ? From(r) : null;

    public async Task<(SaveOutcome Outcome, ReportDocumentModel? Report)> CreateAsync(
        string ownerId, string ownerName, ReportContent c, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(c);
        if (await db.ReportDocuments.CountAsync(r => r.OwnerId == ownerId, ct) >= MaxReports) return (SaveOutcome.TooMany, null);
        DateTimeOffset now = time.GetUtcNow();
        var r = new ReportDocument { Id = Guid.CreateVersion7(now), OwnerId = ownerId, CreatedAt = now, Version = 0 };
        Apply(r, ownerName, c, now);
        db.ReportDocuments.Add(r);
        await db.SaveChangesAsync(ct);
        return (SaveOutcome.Saved, From(r));
    }

    /// <summary>Replaces a report. Only its owner may; another user's shared report is Forbidden. With If-Match, only when unchanged.</summary>
    public async Task<(SaveOutcome Outcome, ReportDocumentModel? Report)> UpdateAsync(
        Guid id, string userId, string userName, string? ifMatch, ReportContent c, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(c);
        if (await db.ReportDocuments.FirstOrDefaultAsync(r => r.Id == id && (r.OwnerId == userId || r.Visibility == Everyone), ct) is not { } r)
        {
            return (SaveOutcome.NotFound, null);
        }
        if (r.OwnerId != userId) return (SaveOutcome.Forbidden, null);
        if (!string.IsNullOrWhiteSpace(ifMatch) && ifMatch.Trim() != From(r).ETag) return (SaveOutcome.Stale, null);
        Apply(r, userName, c, time.GetUtcNow());
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return (SaveOutcome.Stale, null);
        }
        return (SaveOutcome.Saved, From(r));
    }

    public async Task<SaveOutcome> DeleteAsync(Guid id, string userId, CancellationToken ct)
    {
        if (await db.ReportDocuments.Where(r => r.Id == id && r.OwnerId == userId).ExecuteDeleteAsync(ct) > 0) return SaveOutcome.Saved;
        return await db.ReportDocuments.AnyAsync(r => r.Id == id && r.Visibility == Everyone, ct) ? SaveOutcome.Forbidden : SaveOutcome.NotFound;
    }

    private static void Apply(ReportDocument r, string ownerName, ReportContent c, DateTimeOffset now)
    {
        bool finalising = c.Status == ReportStatus.Final && r.Status != ReportStatus.Final;
        r.OwnerName = ownerName.Length > 256 ? ownerName[..256] : ownerName;
        r.Title = c.Title;
        r.Preset = c.Preset;
        r.Range = c.Range;
        r.From = c.From;
        r.To = c.To;
        r.Blocks = JsonSerializer.Serialize(c.Blocks, Json);
        r.Status = c.Status;
        r.FinalizedAt = c.Status == ReportStatus.Final ? finalising ? now : r.FinalizedAt ?? now : null;
        r.Visibility = c.Visibility == DashboardVisibility.Everyone ? Everyone : "private";
        r.Version++;
        r.UpdatedAt = now;
    }

    private static ReportDocumentModel From(ReportDocument r) => new(
        r.Id, r.Title, r.Preset, r.Range, r.From, r.To, JsonSerializer.Deserialize<List<ReportBlock>>(r.Blocks, Json) ?? [],
        r.Status, r.FinalizedAt, r.Visibility == Everyone ? DashboardVisibility.Everyone : DashboardVisibility.Private,
        r.OwnerId, r.OwnerName, r.Version, r.CreatedAt, r.UpdatedAt);

    /// <summary>Line ends made "\n", no other control characters, trimmed; null when empty.</summary>
    private static string? Clean(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        string t = new string([.. s.ReplaceLineEndings("\n").Where(c => c == '\n' || !char.IsControl(c))]).Trim();
        return t.Length == 0 ? null : t;
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex BlockId();
}
