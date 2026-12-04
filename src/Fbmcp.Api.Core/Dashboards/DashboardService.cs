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

/// <summary>A dashboard as stored, with its tiles read back.</summary>
internal sealed record DashboardDocument(Guid Id, string Title, IReadOnlyList<DashboardTile> Tiles, int Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public string ETag => $"\"d{Version}\"";
}

internal enum SaveOutcome
{
    Saved,
    NotFound,
    Stale,
    TooMany,
}

/// <summary>A user's own AI-mode dashboards (docs/features/dashboards.md). Every call is scoped to the owner.</summary>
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

    public async Task<IReadOnlyList<DashboardDocument>> ListAsync(string ownerId, CancellationToken ct) =>
        (await db.Dashboards.AsNoTracking().Where(d => d.OwnerId == ownerId).OrderBy(d => d.CreatedAt).ToListAsync(ct)).Select(From).ToList();

    public async Task<DashboardDocument?> GetAsync(Guid id, string ownerId, CancellationToken ct) =>
        await db.Dashboards.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id && d.OwnerId == ownerId, ct) is { } d ? From(d) : null;

    public async Task<(SaveOutcome Outcome, DashboardDocument? Dashboard)> CreateAsync(
        string ownerId, string title, IReadOnlyList<DashboardTile> tiles, CancellationToken ct)
    {
        if (await db.Dashboards.CountAsync(d => d.OwnerId == ownerId, ct) >= MaxDashboards)
        {
            return (SaveOutcome.TooMany, null);
        }
        DateTimeOffset now = time.GetUtcNow();
        var d = new Dashboard
        {
            Id = Guid.CreateVersion7(now),
            OwnerId = ownerId,
            Title = title,
            Tiles = JsonSerializer.Serialize(tiles, Json),
            Version = 1,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.Dashboards.Add(d);
        await db.SaveChangesAsync(ct);
        return (SaveOutcome.Saved, From(d));
    }

    /// <summary>Replaces the title and tiles. With <paramref name="ifMatch"/>, only when it is still the current ETag.</summary>
    public async Task<(SaveOutcome Outcome, DashboardDocument? Dashboard)> UpdateAsync(
        Guid id, string ownerId, string? ifMatch, string title, IReadOnlyList<DashboardTile> tiles, CancellationToken ct)
    {
        if (await db.Dashboards.FirstOrDefaultAsync(x => x.Id == id && x.OwnerId == ownerId, ct) is not { } d)
        {
            return (SaveOutcome.NotFound, null);
        }
        if (!string.IsNullOrWhiteSpace(ifMatch) && ifMatch.Trim() != From(d).ETag)
        {
            return (SaveOutcome.Stale, null);
        }
        d.Title = title;
        d.Tiles = JsonSerializer.Serialize(tiles, Json);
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

    public async Task<bool> DeleteAsync(Guid id, string ownerId, CancellationToken ct) =>
        await db.Dashboards.Where(d => d.Id == id && d.OwnerId == ownerId).ExecuteDeleteAsync(ct) > 0;

    private static DashboardDocument From(Dashboard d) => new(
        d.Id, d.Title, JsonSerializer.Deserialize<List<DashboardTile>>(d.Tiles, Json) ?? [], d.Version, d.CreatedAt, d.UpdatedAt);

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex TileId();
}
