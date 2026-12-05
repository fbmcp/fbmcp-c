// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using Fbmcp.Api.Core.Segments;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.Core.Maintenance;

/// <summary>
/// Day partitions of row_segments (docs/database.md). Ingest creates them on demand, a month at a time, because the
/// partition key is the day the event happened, which can be any day. Retention drops whole days.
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
    /// Drops the day partitions (row_segments_pyyyyMMdd) whose day ends before <paramref name="before"/>, and the
    /// rollups of those days. Returns the dropped names.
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
#pragma warning disable EF1002 // The name was read from pg_class and matched the yyyyMMdd pattern.
                await db.Database.ExecuteSqlRawAsync($"DROP TABLE {name}", ct);
#pragma warning restore EF1002
                dropped.Add(name);
            }
        }
        long minute = SegmentFormat.MinuteOf(before.ToUnixTimeMilliseconds() * 1_000_000L);
        await db.Database.ExecuteSqlAsync($"DELETE FROM row_rollup_1m WHERE minute < {minute} AND minute >= 1440", ct);
        await db.Database.ExecuteSqlAsync($"DELETE FROM row_rollup_num_1m WHERE minute < {minute} AND minute >= 1440", ct);
        await db.Database.ExecuteSqlAsync($"DELETE FROM rule_rollup_1m WHERE minute < {minute}", ct);
        if (dropped.Count > 0) catalog.ForgetDays();
        return dropped;
    }

    internal static bool TryParsePartitionEnd(string name, out DateTimeOffset end)
    {
        end = default;
        if (!SegmentCatalog.TryParseDay(name, out DateOnly day)) return false;
        end = new DateTimeOffset(day.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        return true;
    }

    internal static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
