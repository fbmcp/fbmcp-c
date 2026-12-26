// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace Fbmcp.Api.IntegrationTests;

/// <summary>The conversion of a database with one table per day to one per month (docs/database.md).</summary>
public sealed class MonthPartitionsTests : IAsyncLifetime
{
    private readonly string _database = "fbmcpc_test_" + Guid.NewGuid().ToString("N")[..12];
    private readonly string _server = Environment.GetEnvironmentVariable("FBMCPC_TEST_POSTGRES") ?? "Host=localhost";

    private string ConnectionString => new NpgsqlConnectionStringBuilder(_server) { Database = _database, Pooling = false }.ConnectionString;

    public Task InitializeAsync() => OnServerAsync($"CREATE DATABASE {_database}");

    public Task DisposeAsync() => OnServerAsync($"DROP DATABASE IF EXISTS {_database} WITH (FORCE)");

    [Fact]
    public async Task Day_tables_become_month_tables_with_every_segment_and_a_stopped_conversion_goes_on()
    {
        await using FbmcpDbContext db = Open();
        IMigrator migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261224081702_AutoReports");
        foreach (string day in (string[])["2026-02-27", "2026-02-28", "2026-03-01", "2026-12-31"])
        {
            string next = DateOnly.Parse(day, CultureInfo.InvariantCulture).AddDays(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            await ExecuteAsync($"CREATE TABLE row_segments_p{day.Replace("-", "", StringComparison.Ordinal)} PARTITION OF row_segments FOR VALUES FROM ('{day}') TO ('{next}')");
        }
        // Rows without a time, two days of one month, and a rule row.
        await InsertAsync(1, "1970-01-01", 3, "");
        await InsertAsync(2, "2026-02-27", 10, "");
        await InsertAsync(3, "2026-02-28", 20, "slow");
        await InsertAsync(4, "2026-03-01", 40, "");
        await InsertAsync(5, "2026-12-31", 80, "");
        string before = await ContentAsync();

        // A table in the way stops the conversion at December, after the months before it were committed.
        await ExecuteAsync("CREATE TABLE row_segments_p202612 (x int)");
        PostgresException stopped = await Assert.ThrowsAsync<PostgresException>(() => migrator.MigrateAsync());
        Assert.Equal(PostgresErrorCodes.DuplicateTable, stopped.SqlState);
        Assert.Equal(before, await ContentAsync());
        Assert.Contains("row_segments_p20261231", await PartitionsAsync(), StringComparison.Ordinal);
        Assert.Contains("row_segments_p202602,", await PartitionsAsync(), StringComparison.Ordinal);

        await ExecuteAsync("DROP TABLE row_segments_p202612");
        await migrator.MigrateAsync();

        Assert.Equal("row_segments_p197001,row_segments_p202602,row_segments_p202603,row_segments_p202612", await PartitionsAsync());
        Assert.Equal(before, await ContentAsync());
        Assert.Equal("0", await ScalarAsync("SELECT count(*)::text FROM pg_class WHERE relname ~ '^row_segments_p[0-9]{8}'"));
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        // The compressed columns still are not compressed again by PostgreSQL.
        Assert.Equal("e", await ScalarAsync("SELECT attstorage::text FROM pg_attribute WHERE attrelid = 'row_segments_p202602'::regclass AND attname = 'data'"));
    }

    private Task<string> ContentAsync() => ScalarAsync(
        "SELECT string_agg(concat_ws('|', seg_id, event_day, run_id, row_count, rule, encode(data, 'hex')), ',' ORDER BY seg_id) FROM row_segments");

    private Task<string> PartitionsAsync() => ScalarAsync(
        "SELECT string_agg(inhrelid::regclass::text, ',' ORDER BY inhrelid::regclass::text) FROM pg_inherits WHERE inhparent = 'row_segments'::regclass");

    private Task InsertAsync(int id, string day, int rows, string rule) => ExecuteAsync($"""
        INSERT INTO row_segments (seg_id, event_day, run_id, workflow, source_key, instance, cycle_id, backup_dir, config_hash,
            request, received_at, row_count, timed_rows, ts_min, ts_max, attrs, tags, open_attrs, raw_length, data, rule)
        VALUES ({id}, '{day}', 'run-{id}', 'wf', 1, 'a', '', '', '', {id}, now(), {rows}, {rows}, 0, 0, '[]', '[]', '[]', 1, '\x0{id}', '{rule}')
        """.Replace("'[]'", "'{}'", StringComparison.Ordinal));

    private FbmcpDbContext Open() =>
        new(new DbContextOptionsBuilder<FbmcpDbContext>().UseFbmcp(ConnectionString).Options);

    private async Task ExecuteAsync(string sql) => await ScalarAsync(sql);

    private async Task<string> ScalarAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(ConnectionString);
        await conn.OpenAsync();
#pragma warning disable CA2100 // Built from constants of this test.
        await using var cmd = new NpgsqlCommand(sql, conn);
#pragma warning restore CA2100
        return await cmd.ExecuteScalarAsync() as string ?? "";
    }

    private async Task OnServerAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(_server) { Database = "postgres" }.ConnectionString);
        await conn.OpenAsync();
#pragma warning disable CA2100 // The name is made here.
        await using var cmd = new NpgsqlCommand(sql, conn);
#pragma warning restore CA2100
        await cmd.ExecuteNonQueryAsync();
    }
}
