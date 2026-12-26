// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using Fbmcp.Api.Core.Segments;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.Core.Maintenance;

/// <summary>
/// Month partitions of row_segments (docs/database.md). Ingest creates them on demand, because the partition key is the
/// day the event happened, which can be any day. Retention drops whole months, and the old days of the month it cuts.
/// </summary>
internal sealed class PartitionService(FbmcpDbContext db, SegmentCatalog catalog)
{
    /// <summary>
    /// Refreshes the planner's statistics. Segments are append-only, so this replaces vacuuming during the load
    /// (docs/features/retention.md): one pass a day, not several while rows arrive.
    /// </summary>
    public async Task AnalyzeAsync(CancellationToken ct) =>
        await db.Database.ExecuteSqlRawAsync("ANALYZE row_segments; ANALYZE row_rollup_1m; ANALYZE row_rollup_num_1m; ANALYZE sources", ct);

    /// <summary>
    /// Deletes the segments of the days that end before <paramref name="before"/>, and the rollups of those days: whole
    /// month partitions (row_segments_pyyyyMM) are dropped, and the month the cutoff falls in loses its old days.
    /// Returns the dropped names.
    /// </summary>
    public async Task<IReadOnlyList<string>> DropBeforeAsync(DateTimeOffset before, CancellationToken ct)
    {
        List<string> names = await db.Database.SqlQuery<string>($"""
            SELECT c.relname AS "Value" FROM pg_inherits i
            JOIN pg_class c ON c.oid = i.inhrelid JOIN pg_class p ON p.oid = i.inhparent
            WHERE p.relname = 'row_segments'
            """).ToListAsync(ct);
        var dropped = new List<string>();
        foreach (string name in names.Order(StringComparer.Ordinal))
        {
            // The partition of rows without a time is kept.
            if (TryParsePartitionEnd(name, out DateTimeOffset end) && end <= before && end.Year > 1970)
            {
#pragma warning disable EF1002 // The name was read from pg_class and matched the yyyyMM pattern.
                await db.Database.ExecuteSqlRawAsync($"DROP TABLE {name}", ct);
#pragma warning restore EF1002
                dropped.Add(name);
            }
        }
        // The days before the cutoff in the month it falls in. The day of rows without a time (1970-01-01) is kept.
        DateOnly cutoff = DateOnly.FromDateTime(before.UtcDateTime);
        DateOnly month = SegmentCatalog.MonthOf(cutoff);
        if (cutoff > month && month.Year > 1970)
        {
            await db.Database.ExecuteSqlAsync($"DELETE FROM row_segments WHERE event_day >= {month} AND event_day < {cutoff}", ct);
        }
        long minute = SegmentFormat.MinuteOf(before.ToUnixTimeMilliseconds() * 1_000_000L);
        await db.Database.ExecuteSqlAsync($"DELETE FROM row_rollup_1m WHERE minute < {minute} AND minute >= 1440", ct);
        await db.Database.ExecuteSqlAsync($"DELETE FROM row_rollup_num_1m WHERE minute < {minute} AND minute >= 1440", ct);
        await db.Database.ExecuteSqlAsync($"DELETE FROM rule_rollup_1m WHERE minute < {minute}", ct);
        if (dropped.Count > 0) catalog.ForgetMonths();
        return dropped;
    }

    internal static bool TryParsePartitionEnd(string name, out DateTimeOffset end)
    {
        end = default;
        if (!SegmentCatalog.TryParseMonth(name, out DateOnly month)) return false;
        end = new DateTimeOffset(month.AddMonths(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        return true;
    }

    internal static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
