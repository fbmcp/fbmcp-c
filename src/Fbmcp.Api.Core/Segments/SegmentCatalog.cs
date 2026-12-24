// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Globalization;
using Npgsql;
using NpgsqlTypes;

namespace Fbmcp.Api.Core.Segments;

/// <summary>Where a segment's rows come from: one row of the sources table.</summary>
internal sealed record SourceKey(string Terminal, string Archive, string InnerArchive, string File);

/// <summary>
/// Process-wide state of the segment store: source keys and existing day partitions (both cached, so a request
/// usually needs neither query), the cap on concurrent writers, and a version that changes with every stored
/// request (the ETag of chart answers, docs/performance/chart-rollups.md).
/// </summary>
internal sealed class SegmentCatalog(Microsoft.Extensions.Options.IOptions<IngestOptions> options) : IDisposable
{
    private readonly ConcurrentDictionary<SourceKey, int> _sources = new();
    private readonly ConcurrentDictionary<int, SourceKey> _sourcesByKey = new();
    private readonly ConcurrentDictionary<DateOnly, bool> _days = new();
    private readonly SemaphoreSlim _ddl = new(1, 1);
    private long _version = DateTime.UtcNow.Ticks;
    private volatile bool _daysLoaded;
    private volatile int _loadedUpTo = -1;

    /// <summary>Concurrent COPYs. More sessions mostly add contention (docs/performance/ingest-path.md).</summary>
    public SemaphoreSlim Writers { get; } = new(Math.Max(1, options.Value.Writers), Math.Max(1, options.Value.Writers));

    /// <summary>Changes whenever rows are stored.</summary>
    public long Version => Interlocked.Read(ref _version);

    public void Bump() => Interlocked.Increment(ref _version);

    public void Dispose()
    {
        _ddl.Dispose();
        Writers.Dispose();
    }

    public SourceKey? Source(int key) => _sourcesByKey.TryGetValue(key, out SourceKey? s) ? s : null;

    /// <summary>The keys of the given sources, inserting the new ones.</summary>
    public async Task<int[]> KeysAsync(NpgsqlConnection conn, IReadOnlyList<SourceKey> sources, CancellationToken ct)
    {
        // Always write the request's sources instead of trusting a cache hit: the table can be emptied behind this
        // process (a demo reset truncates it), and a cached key would then point at nothing.
        List<SourceKey> distinct = [.. sources.Distinct()];
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO sources (terminal, archive, inner_archive, file)
            SELECT * FROM unnest($1::text[], $2::text[], $3::text[], $4::text[]) ON CONFLICT DO NOTHING
            """, conn))
        {
            AddColumns(insert, distinct);
            await insert.ExecuteNonQueryAsync(ct);
        }
        await using (var select = new NpgsqlCommand("""
            SELECT s.source_key, s.terminal, s.archive, s.inner_archive, s.file FROM sources s
            JOIN unnest($1::text[], $2::text[], $3::text[], $4::text[]) AS u(t, a, i, f)
              ON s.terminal = u.t AND s.archive = u.a AND s.inner_archive = u.i AND s.file = u.f
            """, conn))
        {
            AddColumns(select, distinct);
            await using NpgsqlDataReader r = await select.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) Remember(r.GetInt32(0), new SourceKey(r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4)));
        }
        var keys = new int[sources.Count];
        for (int i = 0; i < sources.Count; i++)
        {
            if (!_sources.TryGetValue(sources[i], out keys[i])) throw new InvalidOperationException("A source has no key after it was inserted.");
        }
        return keys;
    }

    /// <summary>
    /// Loads the sources when new ones were stored since the last load: after a restart, or by another instance.
    /// Until then <see cref="Source"/> has no name for its rows.
    /// </summary>
    public async Task EnsureSourcesAsync(NpgsqlConnection conn, CancellationToken ct)
    {
        int upTo;
        await using (var newest = new NpgsqlCommand("SELECT max(source_key) FROM sources", conn))
        {
            if (await newest.ExecuteScalarAsync(ct) is not int key || key == _loadedUpTo) return;
            upTo = key;
        }
        await LoadSourcesAsync(conn, ct);
        _loadedUpTo = upTo;
    }

    /// <summary>Loads every source (they are few: one per file read), so reads can name them without a join.</summary>
    public async Task LoadSourcesAsync(NpgsqlConnection conn, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT source_key, terminal, archive, inner_archive, file FROM sources", conn);
        await using NpgsqlDataReader r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) Remember(r.GetInt32(0), new SourceKey(r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4)));
    }

    private void Remember(int key, SourceKey s)
    {
        _sources[s] = key;
        _sourcesByKey[key] = s;
    }

    private static void AddColumns(NpgsqlCommand cmd, List<SourceKey> list)
    {
        cmd.Parameters.Add(new NpgsqlParameter { Value = list.Select(s => s.Terminal).ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
        cmd.Parameters.Add(new NpgsqlParameter { Value = list.Select(s => s.Archive).ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
        cmd.Parameters.Add(new NpgsqlParameter { Value = list.Select(s => s.InnerArchive).ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
        cmd.Parameters.Add(new NpgsqlParameter { Value = list.Select(s => s.File).ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
    }

    /// <summary>
    /// Creates the day partitions the segments need. A missing day creates its whole month at once: creating a
    /// partition waits for the COPYs in flight, so it should happen rarely, not once per day of logs.
    /// </summary>
    public async Task EnsureDaysAsync(NpgsqlConnection conn, IEnumerable<DateOnly> days, CancellationToken ct)
    {
        if (!_daysLoaded) await LoadDaysAsync(conn, ct);
        var months = days.Where(d => !_days.ContainsKey(d)).Select(d => new DateOnly(d.Year, d.Month, 1)).Distinct().ToList();
        if (months.Count == 0) return;
        await _ddl.WaitAsync(ct);
        try
        {
            foreach (DateOnly month in months)
            {
                await using NpgsqlTransaction tx = await conn.BeginTransactionAsync(ct);
                // Several fbmcp-c instances may share the database.
                await using (var lockCmd = new NpgsqlCommand("SELECT pg_advisory_xact_lock(7243001)", conn, tx))
                {
                    await lockCmd.ExecuteNonQueryAsync(ct);
                }
                for (DateOnly d = month; d < month.AddMonths(1); d = d.AddDays(1))
                {
                    if (_days.ContainsKey(d)) continue;
#pragma warning disable CA2100 // The name and bounds are built from dates only.
                    await using var cmd = new NpgsqlCommand(
                        $"CREATE TABLE IF NOT EXISTS {PartitionName(d)} PARTITION OF row_segments FOR VALUES FROM ('{Iso(d)}') TO ('{Iso(d.AddDays(1))}')", conn, tx);
#pragma warning restore CA2100
                    await cmd.ExecuteNonQueryAsync(ct);
                }
                await tx.CommitAsync(ct);
                for (DateOnly d = month; d < month.AddMonths(1); d = d.AddDays(1)) _days[d] = true;
            }
        }
        finally
        {
            _ddl.Release();
        }
    }

    /// <summary>Forgets the partitions, after retention dropped some.</summary>
    public void ForgetDays()
    {
        _days.Clear();
        _daysLoaded = false;
    }

    private async Task LoadDaysAsync(NpgsqlConnection conn, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("""
            SELECT c.relname FROM pg_inherits i JOIN pg_class c ON c.oid = i.inhrelid JOIN pg_class p ON p.oid = i.inhparent
            WHERE p.relname = 'row_segments'
            """, conn);
        await using NpgsqlDataReader r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            if (TryParseDay(r.GetString(0), out DateOnly d)) _days[d] = true;
        }
        _daysLoaded = true;
    }

    /// <summary>
    /// The day partitions that exist now, read from the system catalog. Unlike the cache, this sees partitions another
    /// fbmcp-c instance created, and it locks none of them.
    /// </summary>
    public static async Task<List<DateOnly>> ExistingDaysAsync(NpgsqlConnection conn, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("""
            SELECT c.relname FROM pg_inherits i JOIN pg_class c ON c.oid = i.inhrelid JOIN pg_class p ON p.oid = i.inhparent
            WHERE p.relname = 'row_segments'
            """, conn);
        await using NpgsqlDataReader r = await cmd.ExecuteReaderAsync(ct);
        var days = new List<DateOnly>();
        while (await r.ReadAsync(ct))
        {
            if (TryParseDay(r.GetString(0), out DateOnly d)) days.Add(d);
        }
        return days;
    }

    public const string PartitionPrefix = "row_segments_p";

    public static string PartitionName(DateOnly d) => PartitionPrefix + d.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

    public static bool TryParseDay(string name, out DateOnly day)
    {
        day = default;
        return name.StartsWith(PartitionPrefix, StringComparison.Ordinal)
            && DateOnly.TryParseExact(name[PartitionPrefix.Length..], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day);
    }

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
