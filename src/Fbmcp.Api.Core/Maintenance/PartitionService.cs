// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Fbmcp.Api.Core.Maintenance;

/// <summary>Daily partitions of report_rows (docs/plan.md 4.4): today through monthsAhead months always exist.</summary>
internal sealed partial class PartitionService(FbmcpDbContext db, TimeProvider time, ILogger<PartitionService> log)
{
    public const string Prefix = "report_rows_p";

    public async Task EnsureAsync(int monthsAhead, CancellationToken ct)
    {
        DateTime now = time.GetUtcNow().UtcDateTime;
        var today = new DateTime(now.Year, now.Month, now.Day, 0, 0, 0, DateTimeKind.Utc);
        DateTime end = today.AddMonths(Math.Max(0, monthsAhead));
        for (DateTime from = today; from <= end; from = from.AddDays(1))
        {
            DateTime to = from.AddDays(1);
            string name = Name(from);
            string sql = $"CREATE TABLE IF NOT EXISTS {name} PARTITION OF report_rows FOR VALUES FROM ('{Iso(from)}') TO ('{Iso(to)}')";
            try
            {
#pragma warning disable EF1002 // The name and bounds are built from dates only.
                await db.Database.ExecuteSqlRawAsync(sql, ct);
#pragma warning restore EF1002
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation)
            {
                // Rows of that day are in the DEFAULT partition; someone must move them first.
                LogDefaultBlocks(log, name, ex.MessageText);
            }
        }
        long stray = await db.Database.SqlQuery<long>($"SELECT count(*) AS \"Value\" FROM report_rows_default").SingleAsync(ct);
        if (stray > 0)
        {
            LogDefaultNotEmpty(log, stray);
        }
    }

    /// <summary>Drops whole partitions (daily yyyyMMdd or legacy monthly yyyyMM) whose end is before <paramref name="before"/>. Returns the dropped names.</summary>
    public async Task<IReadOnlyList<string>> DropBeforeAsync(DateTimeOffset before, CancellationToken ct)
    {
        List<string> names = await db.Database.SqlQuery<string>($"""
            SELECT c.relname AS "Value" FROM pg_inherits i
            JOIN pg_class c ON c.oid = i.inhrelid JOIN pg_class p ON p.oid = i.inhparent
            WHERE p.relname = 'report_rows' AND c.relname LIKE 'report_rows_p%'
            """).ToListAsync(ct);
        var dropped = new List<string>();
        foreach (string name in names.Order(StringComparer.Ordinal))
        {
            if (TryParsePartitionEnd(name, out DateTimeOffset end) && end <= before)
            {
#pragma warning disable EF1002 // The name was read from pg_class and matched the yyyyMMdd or yyyyMM pattern.
                await db.Database.ExecuteSqlRawAsync($"DROP TABLE {name}", ct);
#pragma warning restore EF1002
                dropped.Add(name);
            }
        }
        return dropped;
    }

    public static string Name(DateTime day) => Prefix + day.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

    internal static bool TryParsePartitionEnd(string name, out DateTimeOffset end)
    {
        end = default;
        if (!name.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }
        string suffix = name[Prefix.Length..];
        if (suffix.Length == 8 && DateTime.TryParseExact(suffix, "yyyyMMdd", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTime day))
        {
            end = new DateTimeOffset(day.AddDays(1), TimeSpan.Zero);
            return true;
        }
        if (suffix.Length == 6 && DateTime.TryParseExact(suffix, "yyyyMM", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTime month))
        {
            end = new DateTimeOffset(month.AddMonths(1), TimeSpan.Zero);
            return true;
        }
        return false;
    }

    private static string Iso(DateTime d) => d.ToString("yyyy-MM-dd'T'00:00:00'Z'", CultureInfo.InvariantCulture);

    [LoggerMessage(LogLevel.Warning, "Partition {Name} cannot be created: {Reason}. Move its rows out of report_rows_default first.")]
    private static partial void LogDefaultBlocks(ILogger log, string name, string reason);

    [LoggerMessage(LogLevel.Warning, "report_rows_default holds {Count} rows; they belong in daily partitions.")]
    private static partial void LogDefaultNotEmpty(ILogger log, long count);
}
