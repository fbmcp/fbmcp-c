// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Fbmcp.Api.Core.Assistant;
using Fbmcp.Api.Core.Dashboards;
using Fbmcp.Api.Data;
using Fbmcp.Auth.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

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

    /// <summary>A chart's tile spec, checked like a dashboard tile's. Without one the chart only shows its snapshot.</summary>
    public TileSpec? Spec { get; init; }

    /// <summary>
    /// A chart's numbers as the portal drew them when the report was finalised, or as an automatic report was made with.
    /// fbmcp-c stores what the portal sends as it is and never reads it; at most 256 KB.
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

/// <summary>What an automatic report is about and where its AI summary stands.</summary>
internal sealed record AutomaticReport(
    string Workspace, string Cadence, DateTimeOffset ProducedAt, bool NoData, bool NewerData, string Ai, string? AiNote);

/// <summary>A report in the list, without its blocks.</summary>
internal sealed record ReportListItem(
    Guid Id, string Title, string? Preset, DateTimeOffset? From, DateTimeOffset? To, string Status, DashboardVisibility Visibility,
    string OwnerId, string OwnerName, int Blocks, DateTimeOffset UpdatedAt, AutomaticReport? Automatic);

/// <summary>A report as stored, with its blocks read back.</summary>
internal sealed record ReportDocumentModel(
    Guid Id, string Title, string? Preset, string? Range, DateTimeOffset? From, DateTimeOffset? To, IReadOnlyList<ReportBlock> Blocks,
    string Status, DateTimeOffset? FinalizedAt, DashboardVisibility Visibility, string OwnerId, string OwnerName, int Version,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, AutomaticReport? Automatic)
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
/// Users' reports. Like dashboards, a report is its owner's; "everyone" lets every
/// signed-in user read it. Export to DOCX and PDF happens in the portal; fbmcp-c only stores the blocks.
/// </summary>
internal sealed partial class ReportDocumentService(FbmcpDbContext db, TimeProvider time, IOptions<AccessOptions> accessOptions, IServiceScopeFactory scopes)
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
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
    internal const string Everyone = "everyone";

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
                bool hasSnapshot = b.Snapshot is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined };
                if (b.Spec is null && !hasSnapshot)
                {
                    Error("spec", "the chart's tile spec, or a snapshot of its numbers");
                    return null;
                }
                TileSpec? spec = b.Spec is null ? null : TileSpecs.Check(b.Spec, at + "spec.", errors);
                if (b.Snapshot is { } snap && snap.GetRawText().Length > MaxSnapshot) Error("snapshot", $"at most {MaxSnapshot / 1024} KB");
                return result with { Title = title, Text = text, Spec = spec, Snapshot = hasSnapshot ? b.Snapshot!.Value.Clone() : null };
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

    private bool SeparateUsers => accessOptions.Value.SeparateUsers;

    /// <summary>
    /// The reports a user may read. Every read goes through this. With separate users: their own, and the automatic ones,
    /// which are about the installation's data and belong to nobody.
    /// </summary>
    private IQueryable<ReportDocument> Readable(string userId) => SeparateUsers
        ? db.ReportDocuments.Where(r => r.OwnerId == userId || (r.Cadence != null && r.Visibility == Everyone))
        : db.ReportDocuments.Where(r => r.OwnerId == userId || r.Visibility == Everyone);

    /// <summary>The report as its reader sees it: with separate users, one shared before reads as private, which it now is.</summary>
    private ReportDocumentModel Read(ReportDocument r) => SeparateUsers && r.Cadence is null
        ? From(r) with { Visibility = DashboardVisibility.Private }
        : From(r);

    /// <summary>The user's own reports (newest change first), then those they may read.</summary>
    public async Task<IReadOnlyList<ReportListItem>> ListAsync(string userId, CancellationToken ct)
    {
        var rows = await Readable(userId).AsNoTracking()
            .OrderBy(r => r.OwnerId != userId).ThenByDescending(r => r.UpdatedAt)
            .Select(r => new
            {
                r.Id,
                r.Title,
                r.Preset,
                r.From,
                r.To,
                r.Status,
                r.Visibility,
                r.OwnerId,
                r.OwnerName,
                r.UpdatedAt,
                r.Workspace,
                r.Cadence,
                r.ProducedAt,
                r.NoData,
                r.NewerData,
                r.AiState,
                r.AiNote,
            })
            .ToListAsync(ct);
        // The blocks hold every chart's numbers: the list counts them in the database and leaves them there.
        Guid[] ids = [.. rows.Select(r => r.Id)];
        Dictionary<Guid, int> blocks = (await db.Database.SqlQuery<BlockCount>($"""
            SELECT id AS "Id", jsonb_array_length(blocks) AS "Blocks" FROM report_documents WHERE id = ANY({ids})
            """).ToListAsync(ct)).ToDictionary(b => b.Id, b => b.Blocks);
        return [.. rows.Select(r => new ReportListItem(r.Id, r.Title, r.Preset, r.From, r.To, r.Status,
            SeparateUsers && r.Cadence is null ? DashboardVisibility.Private : VisibilityOf(r.Visibility),
            r.OwnerId, r.OwnerName, blocks.GetValueOrDefault(r.Id), r.UpdatedAt,
            AutomaticOf(r.Workspace, r.Cadence, r.ProducedAt, r.NoData, r.NewerData, r.AiState, r.AiNote)))];
    }

    private sealed record BlockCount(Guid Id, int Blocks);

    private static DashboardVisibility VisibilityOf(string v) => v == Everyone ? DashboardVisibility.Everyone : DashboardVisibility.Private;

    private static AutomaticReport? AutomaticOf(string? workspace, string? cadence, DateTimeOffset? at, bool noData, bool newer, string? ai, string? note) =>
        cadence is null ? null : new AutomaticReport(workspace ?? "", cadence, at ?? default, noData, newer, ai ?? ReportAiStates.Never, note);

    public async Task<ReportDocumentModel?> GetAsync(Guid id, string userId, CancellationToken ct) =>
        await Readable(userId).AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct) is { } r ? Read(r) : null;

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
        if (await Readable(userId).FirstOrDefaultAsync(r => r.Id == id, ct) is not { } r)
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

    /// <summary>Deletes the user's own report, or, for operators and admins, an automatic one.</summary>
    public async Task<SaveOutcome> DeleteAsync(Guid id, string userId, bool isOperator, CancellationToken ct)
    {
        if (await db.ReportDocuments.Where(r => r.Id == id && r.OwnerId == userId).ExecuteDeleteAsync(ct) > 0) return SaveOutcome.Saved;
        if (isOperator)
        {
            // An automatic report belongs to no user, so the users' account cannot delete it.
            await using AsyncServiceScope scope = scopes.CreateWorkerScope();
            FbmcpDbContext all = scope.ServiceProvider.GetRequiredService<FbmcpDbContext>();
            if (await all.ReportDocuments.Where(r => r.Id == id && r.Cadence != null).ExecuteDeleteAsync(ct) > 0) return SaveOutcome.Saved;
        }
        return await Readable(userId).AnyAsync(r => r.Id == id, ct) ? SaveOutcome.Forbidden : SaveOutcome.NotFound;
    }

    internal static void Apply(ReportDocument r, string ownerName, ReportContent c, DateTimeOffset now)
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

    internal static ReportDocumentModel From(ReportDocument r) => new(
        r.Id, r.Title, r.Preset, r.Range, r.From, r.To, JsonSerializer.Deserialize<List<ReportBlock>>(r.Blocks, Json) ?? [],
        r.Status, r.FinalizedAt, VisibilityOf(r.Visibility),
        r.OwnerId, r.OwnerName, r.Version, r.CreatedAt, r.UpdatedAt,
        AutomaticOf(r.Workspace, r.Cadence, r.ProducedAt, r.NoData, r.NewerData, r.AiState, r.AiNote));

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
