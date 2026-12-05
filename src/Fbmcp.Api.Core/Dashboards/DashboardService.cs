// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.Core.Dashboards;

/// <summary>
/// One tile of a dashboard: an id the portal picks, its width in columns of a 12-column grid, its height in rows of
/// 40 px (null: as tall as its content), and its spec.
/// </summary>
internal sealed record DashboardTile(string Id, int Width, TileSpec Spec, int? Height = null);

/// <summary>
/// A dashboard's filter bar: one time, workflow and terminal for the tiles that have none of their own. The portal
/// applies it when it draws the tiles; the tiles' specs stay as saved. Give <see cref="Range"/>, or <see cref="From"/>
/// and <see cref="To"/>, or neither.
/// </summary>
internal sealed record DashboardFilters
{
    /// <summary>A relative range, like a tile's: today, yesterday, last_week, last_Nd or last_Nh.</summary>
    public string? Range { get; init; }

    /// <summary>The start of a fixed range, with <see cref="To"/>.</summary>
    public DateTimeOffset? From { get; init; }

    /// <summary>The end of a fixed range, exclusive.</summary>
    public DateTimeOffset? To { get; init; }

    public string? Workflow { get; init; }

    public string? Terminal { get; init; }
}

/// <summary>Who may read a dashboard. Only its owner ever changes or deletes it.</summary>
internal enum DashboardVisibility
{
    /// <summary>Only the owner.</summary>
    [JsonStringEnumMemberName("private")] Private,

    /// <summary>Every signed-in user, read-only.</summary>
    [JsonStringEnumMemberName("everyone")] Everyone,
}

/// <summary>A dashboard as stored, with its tiles read back.</summary>
internal sealed record DashboardDocument(
    Guid Id, string Title, IReadOnlyList<DashboardTile> Tiles, int Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
    DashboardFilters? Filters = null, string OwnerId = "", string OwnerName = "", DashboardVisibility Visibility = DashboardVisibility.Private)
{
    public string ETag => $"\"d{Version}\"";
}

/// <summary>What a save stores besides the title and tiles.</summary>
internal sealed record DashboardExtras(DashboardFilters? Filters = null, DashboardVisibility Visibility = DashboardVisibility.Private);

internal enum SaveOutcome
{
    Saved,
    NotFound,
    Stale,
    TooMany,

    /// <summary>Another user's shared dashboard: readable, but only its owner changes it.</summary>
    Forbidden,
}

/// <summary>
/// Users' dashboards (docs/features/dashboards.md). A user reads their own and those others share with everyone;
/// only the owner changes or deletes one.
/// </summary>
internal sealed partial class DashboardService(FbmcpDbContext db, TimeProvider time)
{
    public const int MaxDashboards = 50;
    public const int MaxTiles = 24;
    public const int Columns = 12;
    public const int MinHeight = 4;
    public const int MaxHeight = 24;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    /// <summary>Checks a title and tiles; fills the specs' defaults. Errors are keyed by field ("tiles[1].spec.range").</summary>
    public static (string Title, List<DashboardTile> Tiles) Check(string? title, IReadOnlyList<DashboardTile>? tiles, Dictionary<string, string[]> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        if (string.IsNullOrWhiteSpace(title) || title.Trim().Length > 80)
        {
            errors["title"] = ["1-80 characters"];
        }
        var checkedTiles = new List<DashboardTile>();
        tiles ??= [];
        if (tiles.Count > MaxTiles)
        {
            errors["tiles"] = [$"at most {MaxTiles} tiles"];
        }
        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < tiles.Count; i++)
        {
            DashboardTile t = tiles[i];
            string at = $"tiles[{i}].";
            if (t is null || t.Spec is null)
            {
                errors[$"tiles[{i}]"] = ["a tile with id, width and spec"];
                continue;
            }
            if (t.Id is null || !TileId().IsMatch(t.Id)) errors[at + "id"] = ["1-64 letters, digits, '_', '-'"];
            else if (!ids.Add(t.Id)) errors[at + "id"] = ["used by another tile"];
            if (t.Width is < 1 or > Columns) errors[at + "width"] = [$"1-{Columns} columns of a {Columns}-column grid"];
            if (t.Height is < MinHeight or > MaxHeight) errors[at + "height"] = [$"{MinHeight}-{MaxHeight} rows of 40 px, or null"];
            checkedTiles.Add(t with { Spec = TileSpecs.Check(t.Spec, at + "spec.", errors) });
        }
        return (title?.Trim() ?? "", checkedTiles);
    }

    /// <summary>Checks a filter bar like a tile's range, workflow and terminal. Null when it sets nothing.</summary>
    public static DashboardFilters? CheckFilters(DashboardFilters? f, Dictionary<string, string[]> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        if (f is null)
        {
            return null;
        }
        void Error(string field, string message) => errors["filters." + field] = [message];
        string? range = string.IsNullOrWhiteSpace(f.Range) ? null : f.Range.Trim().ToLowerInvariant();
        string? workflow = string.IsNullOrWhiteSpace(f.Workflow) ? null : f.Workflow.Trim();
        string? terminal = string.IsNullOrWhiteSpace(f.Terminal) ? null : f.Terminal.Trim();
        bool hasFixed = f.From is not null || f.To is not null;
        if (range is not null && hasFixed) Error("range", "give range, or from and to, not both");
        else if (range is not null && TileSpecs.RangeError(range) is { } rangeError) Error("range", rangeError);
        else if (hasFixed)
        {
            if (f.From is null) Error("from", "required with to");
            else if (f.To is null) Error("to", "required with from");
            else if (f.To <= f.From) Error("to", "must be after from");
            else if (f.To - f.From > TimeSpan.FromDays(TileSpecs.MaxDays)) Error("to", $"the range may be at most {TileSpecs.MaxDays} days");
        }
        if (workflow is { Length: > 128 }) Error("workflow", "at most 128 characters, or leave it out");
        if (terminal is { Length: > 256 }) Error("terminal", "at most 256 characters, or leave it out");
        var result = new DashboardFilters { Range = range, From = f.From, To = f.To, Workflow = workflow, Terminal = terminal };
        return range is null && !hasFixed && workflow is null && terminal is null ? null : result;
    }

    private const string Everyone = "everyone";

    /// <summary>The user's own dashboards (oldest first), then those others share (oldest first).</summary>
    public async Task<IReadOnlyList<DashboardDocument>> ListAsync(string userId, CancellationToken ct) =>
        (await db.Dashboards.AsNoTracking()
            .Where(d => d.OwnerId == userId || d.Visibility == Everyone)
            .OrderBy(d => d.OwnerId != userId).ThenBy(d => d.CreatedAt)
            .ToListAsync(ct)).Select(From).ToList();

    /// <summary>One of the user's own dashboards, or one another user shares; null otherwise.</summary>
    public async Task<DashboardDocument?> GetAsync(Guid id, string userId, CancellationToken ct) =>
        await db.Dashboards.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id && (d.OwnerId == userId || d.Visibility == Everyone), ct) is { } d
            ? From(d)
            : null;

    public async Task<(SaveOutcome Outcome, DashboardDocument? Dashboard)> CreateAsync(
        string ownerId, string ownerName, string title, IReadOnlyList<DashboardTile> tiles, DashboardExtras extras, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(extras);
        if (await db.Dashboards.CountAsync(d => d.OwnerId == ownerId, ct) >= MaxDashboards)
        {
            return (SaveOutcome.TooMany, null);
        }
        DateTimeOffset now = time.GetUtcNow();
        var d = new Dashboard
        {
            Id = Guid.CreateVersion7(now),
            OwnerId = ownerId,
            OwnerName = ownerName,
            Visibility = Name(extras.Visibility),
            Title = title,
            Tiles = JsonSerializer.Serialize(tiles, Json),
            Filters = Serialize(extras.Filters),
            Version = 1,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.Dashboards.Add(d);
        await db.SaveChangesAsync(ct);
        return (SaveOutcome.Saved, From(d));
    }

    /// <summary>
    /// Replaces the title, tiles, filters and visibility. With <paramref name="ifMatch"/>, only when it is still the
    /// current ETag. Another user's shared dashboard is <see cref="SaveOutcome.Forbidden"/>; a private one is not found.
    /// </summary>
    public async Task<(SaveOutcome Outcome, DashboardDocument? Dashboard)> UpdateAsync(
        Guid id, string ownerId, string ownerName, string? ifMatch, string title, IReadOnlyList<DashboardTile> tiles,
        DashboardExtras extras, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(extras);
        if (await db.Dashboards.FirstOrDefaultAsync(x => x.Id == id && (x.OwnerId == ownerId || x.Visibility == Everyone), ct) is not { } d)
        {
            return (SaveOutcome.NotFound, null);
        }
        if (d.OwnerId != ownerId)
        {
            return (SaveOutcome.Forbidden, null);
        }
        if (!string.IsNullOrWhiteSpace(ifMatch) && ifMatch.Trim() != From(d).ETag)
        {
            return (SaveOutcome.Stale, null);
        }
        d.Title = title;
        d.Tiles = JsonSerializer.Serialize(tiles, Json);
        d.Filters = Serialize(extras.Filters);
        d.Visibility = Name(extras.Visibility);
        d.OwnerName = ownerName;
        d.Version++;
        d.UpdatedAt = time.GetUtcNow();
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return (SaveOutcome.Stale, null);
        }
        return (SaveOutcome.Saved, From(d));
    }

    /// <summary>Deletes one of the owner's dashboards. Another user's shared dashboard is Forbidden.</summary>
    public async Task<SaveOutcome> DeleteAsync(Guid id, string ownerId, CancellationToken ct)
    {
        if (await db.Dashboards.Where(d => d.Id == id && d.OwnerId == ownerId).ExecuteDeleteAsync(ct) > 0)
        {
            return SaveOutcome.Saved;
        }
        return await db.Dashboards.AnyAsync(d => d.Id == id && d.Visibility == Everyone, ct) ? SaveOutcome.Forbidden : SaveOutcome.NotFound;
    }

    private static DashboardDocument From(Dashboard d) => new(
        d.Id, d.Title, JsonSerializer.Deserialize<List<DashboardTile>>(d.Tiles, Json) ?? [], d.Version, d.CreatedAt, d.UpdatedAt,
        d.Filters is null ? null : JsonSerializer.Deserialize<DashboardFilters>(d.Filters, Json),
        d.OwnerId, d.OwnerName, d.Visibility == Everyone ? DashboardVisibility.Everyone : DashboardVisibility.Private);

    private static string Name(DashboardVisibility v) => v == DashboardVisibility.Everyone ? Everyone : "private";

    private static string? Serialize(DashboardFilters? f) => f is null ? null : JsonSerializer.Serialize(f, Json);

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex TileId();
}
