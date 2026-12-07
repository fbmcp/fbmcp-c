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

    /// <summary>One workflow for the tiles of every workflow.</summary>
    public string? Workflow { get; init; }

    /// <summary>Several workflows (2-20 ids), instead of <see cref="Workflow"/>.</summary>
    public IReadOnlyList<string>? Workflows { get; init; }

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

/// <summary>What the reading user may do with a dashboard.</summary>
internal static class DashboardAccess
{
    /// <summary>Everything: change, share, delete.</summary>
    public const string Owner = "owner";

    /// <summary>Change the title, tiles and filters; not share or delete.</summary>
    public const string Edit = "edit";

    /// <summary>Read only.</summary>
    public const string View = "view";
}

/// <summary>A dashboard as stored, with its tiles read back. <c>Access</c> is the reader's; <c>SharedWith</c> counts the named users (the owner's view).</summary>
internal sealed record DashboardDocument(
    Guid Id, string Title, IReadOnlyList<DashboardTile> Tiles, int Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
    DashboardFilters? Filters = null, string OwnerId = "", string OwnerName = "", DashboardVisibility Visibility = DashboardVisibility.Private,
    string Access = DashboardAccess.Owner, int SharedWith = 0, string? Folder = null)
{
    public string ETag => $"\"d{Version}\"";
}

/// <summary>What a save stores besides the title and tiles.</summary>
internal sealed record DashboardExtras(DashboardFilters? Filters = null, DashboardVisibility Visibility = DashboardVisibility.Private, string? Folder = null);

internal enum SaveOutcome
{
    Saved,
    NotFound,
    Stale,
    TooMany,

    /// <summary>Readable by the user, but not theirs to change (view access), share or delete (not the owner).</summary>
    Forbidden,

    /// <summary>A share names a user who has not signed in to the portal, the owner, or the same user twice; or there are too many.</summary>
    Invalid,
}

/// <summary>One user a dashboard is shared with. <c>Name</c> is read back; it is not stored with the share.</summary>
internal sealed record DashboardShareEntry(string UserId, string Access, string? Name = null);

/// <summary>A portal user the share dialog can pick.</summary>
internal sealed record PortalUserEntry(string UserId, string Name);

/// <summary>
/// Users' dashboards (docs/features/dashboards.md). A user reads their own, those shared with them by name, and those
/// shared with everyone. Named users may be given edit access; only the owner shares, stops sharing or deletes.
/// </summary>
internal sealed partial class DashboardService(FbmcpDbContext db, TimeProvider time)
{
    public const int MaxDashboards = 50;
    public const int MaxShares = 50;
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
        List<string>? workflows = f.Workflows is { Count: > 0 } ws ? [.. ws.Select(w => w?.Trim() ?? "")] : null;
        if (workflows is not null)
        {
            if (workflow is not null) Error("workflows", "give workflow for one, or workflows for several, not both");
            else if (TileSpecs.WorkflowSetError(workflows) is { } setError) Error("workflows", setError);
        }
        if (terminal is { Length: > 256 }) Error("terminal", "at most 256 characters, or leave it out");
        var result = new DashboardFilters { Range = range, From = f.From, To = f.To, Workflow = workflow, Workflows = workflows, Terminal = terminal };
        return range is null && !hasFixed && workflow is null && workflows is null && terminal is null ? null : result;
    }

    /// <summary>The longest folder name.</summary>
    public const int MaxFolder = 40;

    /// <summary>Checks a folder name: trimmed, 1-40 characters, no control characters. Null (or blank) means no folder.</summary>
    public static string? CheckFolder(string? folder, Dictionary<string, string[]> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        string? f = string.IsNullOrWhiteSpace(folder) ? null : string.Join(' ', folder.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (f is null)
        {
            return null;
        }
        if (f.Length > MaxFolder) errors["folder"] = [$"at most {MaxFolder} characters, or leave it out"];
        else if (f.Any(char.IsControl)) errors["folder"] = ["no control characters"];
        return f;
    }

    private const string Everyone = "everyone";

    /// <summary>The user's own dashboards (oldest first), then those others share with them or everyone (oldest first).</summary>
    public async Task<IReadOnlyList<DashboardDocument>> ListAsync(string userId, CancellationToken ct)
    {
        List<Dashboard> rows = await db.Dashboards.AsNoTracking()
            .Where(d => d.OwnerId == userId || d.Visibility == Everyone || db.DashboardShares.Any(s => s.DashboardId == d.Id && s.UserId == userId))
            .OrderBy(d => d.OwnerId != userId).ThenBy(d => d.CreatedAt)
            .ToListAsync(ct);
        return await WithAccessAsync(rows, userId, ct);
    }

    /// <summary>One of the user's own dashboards, or one shared with them or with everyone; null otherwise.</summary>
    public async Task<DashboardDocument?> GetAsync(Guid id, string userId, CancellationToken ct) =>
        await db.Dashboards.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id
            && (d.OwnerId == userId || d.Visibility == Everyone || db.DashboardShares.Any(s => s.DashboardId == d.Id && s.UserId == userId)), ct) is { } d
            ? (await WithAccessAsync([d], userId, ct))[0]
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
            Folder = extras.Folder,
            Title = title,
            Tiles = JsonSerializer.Serialize(tiles, Json),
            Filters = Serialize(extras.Filters),
            Version = 1,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.Dashboards.Add(d);
        await db.SaveChangesAsync(ct);
        return (SaveOutcome.Saved, From(d, DashboardAccess.Owner, 0));
    }

    /// <summary>
    /// Replaces the title, tiles, filters, visibility and folder. With <paramref name="ifMatch"/>, only when it is still the
    /// current ETag. The owner changes everything. A user with edit access changes the title, tiles and filters; the
    /// visibility, the folder and the owner's name stay as they are. Anyone else who can read it gets <see cref="SaveOutcome.Forbidden"/>;
    /// a dashboard they cannot read is not found.
    /// </summary>
    public async Task<(SaveOutcome Outcome, DashboardDocument? Dashboard)> UpdateAsync(
        Guid id, string userId, string userName, string? ifMatch, string title, IReadOnlyList<DashboardTile> tiles,
        DashboardExtras extras, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(extras);
        if (await db.Dashboards.FirstOrDefaultAsync(x => x.Id == id
                && (x.OwnerId == userId || x.Visibility == Everyone || db.DashboardShares.Any(s => s.DashboardId == x.Id && s.UserId == userId)), ct) is not { } d)
        {
            return (SaveOutcome.NotFound, null);
        }
        string access = await AccessOfAsync(d, userId, ct);
        if (access == DashboardAccess.View)
        {
            return (SaveOutcome.Forbidden, null);
        }
        if (!string.IsNullOrWhiteSpace(ifMatch) && ifMatch.Trim() != From(d, access, 0).ETag)
        {
            return (SaveOutcome.Stale, null);
        }
        d.Title = title;
        d.Tiles = JsonSerializer.Serialize(tiles, Json);
        d.Filters = Serialize(extras.Filters);
        if (access == DashboardAccess.Owner)
        {
            d.Visibility = Name(extras.Visibility);
            d.Folder = extras.Folder;
            d.OwnerName = userName;
        }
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
        return (SaveOutcome.Saved, From(d, access, access == DashboardAccess.Owner ? await db.DashboardShares.CountAsync(s => s.DashboardId == id, ct) : 0));
    }

    /// <summary>Deletes one of the owner's dashboards (its shares go with it). A dashboard the user can read but does not own is Forbidden.</summary>
    public async Task<SaveOutcome> DeleteAsync(Guid id, string ownerId, CancellationToken ct)
    {
        if (await db.Dashboards.Where(d => d.Id == id && d.OwnerId == ownerId).ExecuteDeleteAsync(ct) > 0)
        {
            return SaveOutcome.Saved;
        }
        return await db.Dashboards.AnyAsync(d => d.Id == id
            && (d.Visibility == Everyone || db.DashboardShares.Any(s => s.DashboardId == d.Id && s.UserId == ownerId)), ct)
            ? SaveOutcome.Forbidden
            : SaveOutcome.NotFound;
    }

    /// <summary>The users a dashboard is shared with, by name. Only the owner sees them: anyone else who can read it gets Forbidden.</summary>
    public async Task<(SaveOutcome Outcome, IReadOnlyList<DashboardShareEntry> Shares)> SharesAsync(Guid id, string userId, CancellationToken ct)
    {
        (SaveOutcome gate, _) = await OwnerGateAsync(id, userId, ct);
        if (gate != SaveOutcome.Saved)
        {
            return (gate, []);
        }
        return (SaveOutcome.Saved, await ReadSharesAsync(id, ct));
    }

    /// <summary>
    /// Replaces who a dashboard is shared with. Each user must have signed in to the portal, once, and not be the owner.
    /// An empty list stops the named sharing (a "visibility: everyone" is changed on the dashboard itself).
    /// </summary>
    public async Task<(SaveOutcome Outcome, IReadOnlyList<DashboardShareEntry> Shares, string? Error)> SetSharesAsync(
        Guid id, string ownerId, IReadOnlyList<DashboardShareEntry> shares, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(shares);
        (SaveOutcome gate, Dashboard? d) = await OwnerGateAsync(id, ownerId, ct);
        if (gate != SaveOutcome.Saved)
        {
            return (gate, [], null);
        }
        if (shares.Count > MaxShares)
        {
            return (SaveOutcome.Invalid, [], $"at most {MaxShares} users");
        }
        if (shares.Any(s => s.Access is not (DashboardAccess.View or DashboardAccess.Edit)))
        {
            return (SaveOutcome.Invalid, [], "access is \"view\" or \"edit\"");
        }
        if (shares.Select(s => s.UserId).Distinct(StringComparer.Ordinal).Count() != shares.Count)
        {
            return (SaveOutcome.Invalid, [], "a user is listed twice");
        }
        if (shares.Any(s => s.UserId == d!.OwnerId))
        {
            return (SaveOutcome.Invalid, [], "the owner already has full access");
        }
        string[] ids = [.. shares.Select(s => s.UserId)];
        int known = await db.PortalUsers.CountAsync(u => ids.Contains(u.UserId), ct);
        if (known != ids.Length)
        {
            return (SaveOutcome.Invalid, [], "every user must have signed in to the portal");
        }
        DateTimeOffset now = time.GetUtcNow();
        Dictionary<string, DashboardShare> current = await db.DashboardShares.Where(s => s.DashboardId == id).ToDictionaryAsync(s => s.UserId, ct);
        db.DashboardShares.RemoveRange(current.Values.Where(s => !ids.Contains(s.UserId)));
        foreach (DashboardShareEntry s in shares)
        {
            if (current.TryGetValue(s.UserId, out DashboardShare? row)) row.Access = s.Access;
            else db.DashboardShares.Add(new DashboardShare { DashboardId = id, UserId = s.UserId, Access = s.Access, CreatedAt = now });
        }
        await db.SaveChangesAsync(ct);
        return (SaveOutcome.Saved, await ReadSharesAsync(id, ct), null);
    }

    /// <summary>Remembers a user who signed in, so others can share with them by name.</summary>
    public async Task SeeUserAsync(string userId, string name, CancellationToken ct)
    {
        if (userId.Length is 0 or > 64)
        {
            return;
        }
        name = name.Length > 256 ? name[..256] : name;
        DateTimeOffset now = time.GetUtcNow();
        PortalUserRecord? row = await db.PortalUsers.FirstOrDefaultAsync(u => u.UserId == userId, ct);
        if (row is null)
        {
            db.PortalUsers.Add(new PortalUserRecord { UserId = userId, Name = name, LastSeenAt = now });
        }
        else if (row.Name != name || now - row.LastSeenAt > TimeSpan.FromMinutes(10))
        {
            row.Name = name;
            row.LastSeenAt = now;
        }
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // Two first requests of the same user raced: the other one wrote the row.
        }
    }

    /// <summary>Users who have signed in, by name (most recent first when no search), without <paramref name="selfId"/>.</summary>
    public async Task<IReadOnlyList<PortalUserEntry>> UsersAsync(string? query, string selfId, int max, CancellationToken ct)
    {
        IQueryable<PortalUserRecord> users = db.PortalUsers.AsNoTracking().Where(u => u.UserId != selfId);
        if (!string.IsNullOrWhiteSpace(query))
        {
            string pattern = "%" + query.Trim().Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal) + "%";
            users = users.Where(u => EF.Functions.ILike(u.Name, pattern));
        }
        return (await users.OrderBy(u => u.Name).Take(max).ToListAsync(ct)).Select(u => new PortalUserEntry(u.UserId, u.Name)).ToList();
    }

    /// <summary>Saved when <paramref name="userId"/> owns the dashboard; Forbidden when they can only read it; else NotFound.</summary>
    private async Task<(SaveOutcome, Dashboard?)> OwnerGateAsync(Guid id, string userId, CancellationToken ct)
    {
        if (await db.Dashboards.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id
                && (x.OwnerId == userId || x.Visibility == Everyone || db.DashboardShares.Any(s => s.DashboardId == x.Id && s.UserId == userId)), ct) is not { } d)
        {
            return (SaveOutcome.NotFound, null);
        }
        return (d.OwnerId == userId ? SaveOutcome.Saved : SaveOutcome.Forbidden, d);
    }

    private async Task<IReadOnlyList<DashboardShareEntry>> ReadSharesAsync(Guid id, CancellationToken ct) =>
        await (from s in db.DashboardShares.AsNoTracking()
               where s.DashboardId == id
               join u in db.PortalUsers on s.UserId equals u.UserId into names
               from u in names.DefaultIfEmpty()
               orderby u.Name, s.UserId
               select new DashboardShareEntry(s.UserId, s.Access, u == null ? s.UserId : u.Name)).ToListAsync(ct);

    private async Task<string> AccessOfAsync(Dashboard d, string userId, CancellationToken ct)
    {
        if (d.OwnerId == userId)
        {
            return DashboardAccess.Owner;
        }
        string? share = await db.DashboardShares.Where(s => s.DashboardId == d.Id && s.UserId == userId).Select(s => s.Access).FirstOrDefaultAsync(ct);
        return share == DashboardAccess.Edit ? DashboardAccess.Edit : DashboardAccess.View;
    }

    /// <summary>The documents with the reader's access, and for the owner how many users each is shared with.</summary>
    private async Task<IReadOnlyList<DashboardDocument>> WithAccessAsync(IReadOnlyList<Dashboard> rows, string userId, CancellationToken ct)
    {
        Guid[] ids = [.. rows.Select(r => r.Id)];
        Dictionary<Guid, string> mine = await db.DashboardShares.AsNoTracking()
            .Where(s => s.UserId == userId && ids.Contains(s.DashboardId)).ToDictionaryAsync(s => s.DashboardId, s => s.Access, ct);
        Guid[] owned = [.. rows.Where(r => r.OwnerId == userId).Select(r => r.Id)];
        Dictionary<Guid, int> counts = owned.Length == 0
            ? []
            : await db.DashboardShares.AsNoTracking().Where(s => owned.Contains(s.DashboardId))
                .GroupBy(s => s.DashboardId).Select(g => new { g.Key, N = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.N, ct);
        return [.. rows.Select(r => From(
            r,
            r.OwnerId == userId ? DashboardAccess.Owner : mine.GetValueOrDefault(r.Id) == DashboardAccess.Edit ? DashboardAccess.Edit : DashboardAccess.View,
            counts.GetValueOrDefault(r.Id)))];
    }

    private static DashboardDocument From(Dashboard d, string access, int sharedWith) => new(
        d.Id, d.Title, JsonSerializer.Deserialize<List<DashboardTile>>(d.Tiles, Json) ?? [], d.Version, d.CreatedAt, d.UpdatedAt,
        d.Filters is null ? null : JsonSerializer.Deserialize<DashboardFilters>(d.Filters, Json),
        d.OwnerId, d.OwnerName, d.Visibility == Everyone ? DashboardVisibility.Everyone : DashboardVisibility.Private, access, sharedWith, d.Folder);

    private static string Name(DashboardVisibility v) => v == DashboardVisibility.Everyone ? Everyone : "private";

    private static string? Serialize(DashboardFilters? f) => f is null ? null : JsonSerializer.Serialize(f, Json);

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex TileId();
}
