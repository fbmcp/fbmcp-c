// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

// Loads millions of realistic matched rows into a throwaway database, then times the queries the
// portal makes at each drill-down level, through the same services the API uses.
//
//   dotnet run -c Release --project bench/Fbmcp.Api.Bench -- --rows 10000000 --days 90
//   options: --rows N  --days D  --server "Host=localhost"  --reuse (keep the loaded data)  --runs 5

using System.Diagnostics;
using System.Globalization;
using System.Text;
using Fbmcp.Api.Core;
using Fbmcp.Api.Core.Search;
using Fbmcp.Api.Core.Segments;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

var opt = Options.Parse(args);
const string Database = "fbmcpc_bench";
string server = opt.Server;
string connection = new NpgsqlConnectionStringBuilder(server) { Database = Database, CommandTimeout = 0 }.ToString();

DateTimeOffset end = new(DateTime.UtcNow.Date.AddDays(1), TimeSpan.Zero);
DateTimeOffset start = end.AddDays(-opt.Days);

if (!opt.Reuse)
{
    await using (var admin = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(server) { Database = "postgres" }.ToString()))
    {
        await admin.OpenAsync();
        // The name is a constant above, so building the statement from it is safe.
        await new NpgsqlCommand($"DROP DATABASE IF EXISTS {Database} WITH (FORCE)", admin).ExecuteNonQueryAsync();
        await new NpgsqlCommand($"CREATE DATABASE {Database}", admin).ExecuteNonQueryAsync();
    }
    await using (FbmcpDbContext db = Context(connection))
    {
        await db.Database.MigrateAsync();
    }
    await Load(connection, opt, start);
}

await using (FbmcpDbContext db = Context(connection))
{
    await Report(db, connection, opt, end);
}

static FbmcpDbContext Context(string connection) =>
    new(new DbContextOptionsBuilder<FbmcpDbContext>().UseFbmcp(connection).Options);

static async Task Load(string connection, Options opt, DateTimeOffset start)
{
    string[] workflows = ["atm-errors", "network-timeouts", "printer-faults"];
    double[] weights = [0.45, 0.4, 0.15];
    string[] terminals = Enumerable.Range(1, 200).Select(i => $"T-{i:000}").ToArray();
    string[] levels = ["ERROR", "WARN"];
    string[] messages = ["dispense failure", "host timeout", "card reader jam", "paper out", "socket reset", "retry failed"];
    var rnd = new Random(42);

    await using var conn = new NpgsqlConnection(connection);
    await conn.OpenAsync();

    // One run per workflow and day, as a daily cycle would make, by one agent.
    var runs = new Dictionary<(int Wf, int Day), string>();
    await using (var tx = await conn.BeginTransactionAsync())
    {
        await using (var agent = new NpgsqlCommand(
            "INSERT INTO agents (id, workflows, disabled, created_at, created_by) VALUES ('bench-agent', @wfs, false, now(), 'bench')",
            conn, tx))
        {
            agent.Parameters.AddWithValue("wfs", workflows);
            await agent.ExecuteNonQueryAsync();
        }
        for (int d = 0; d < opt.Days; d++)
        {
            for (int w = 0; w < workflows.Length; w++)
            {
                string runId = $"BENCH{w}{d:00000}".PadRight(26, '0');
                runs[(w, d)] = runId;
                DateTimeOffset at = start.AddDays(d);
                await using var cmd = new NpgsqlCommand("""
                    INSERT INTO runs (run_id, origin, agent_id, workflow_id, revision, config_hash, row_count, status, last_seq, created_at)
                    VALUES (@id, 'cycle', 'bench-agent', @wf, 1, 'bench', 0, 'unknown', 0, @at)
                    """, conn, tx);
                cmd.Parameters.AddWithValue("id", runId);
                cmd.Parameters.AddWithValue("wf", workflows[w]);
                cmd.Parameters.AddWithValue("at", at);
                await cmd.ExecuteNonQueryAsync();
            }
        }
        await tx.CommitAsync();
    }

    var sw = Stopwatch.StartNew();
    long perDay = opt.Rows / opt.Days;
    long written = 0;
    // Rows are stored as segments (docs/performance/segment-storage.md), built and copied as /ingest/rows does it.
    var catalog = new SegmentCatalog(Microsoft.Extensions.Options.Options.Create(new IngestOptions()));
    string[] attrNames = ["duration_ms", "level", "msg"]; // Ordinal order, like the ingest path.
    var values = new AttrValueBox[attrNames.Length];
    long request = 0;
    for (int d = 0; d < opt.Days; d++)
    {
        long dayStartNs = start.AddDays(d).ToUnixTimeMilliseconds() * 1_000_000L;
        string date = start.AddDays(d).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        // Rows of a day in time order, like ingest delivers them; more in daytime than at night.
        var offsets = new long[perDay];
        for (long i = 0; i < perDay; i++)
        {
            double u;
            do { u = rnd.NextDouble(); } while (rnd.NextDouble() > 0.35 + 0.65 * Math.Max(0, Math.Sin((u - 0.25) * 2 * Math.PI)));
            offsets[i] = (long)(u * 86_400_000_000_000L);
        }
        Array.Sort(offsets);

        // One builder per workflow and terminal (a source), cut at 1,000 rows like the agent cuts segments.
        var builders = new Dictionary<(int Wf, int Term), SegmentBuilder>();
        var segments = new List<SegmentMeta>[workflows.Length];
        for (int w = 0; w < workflows.Length; w++) segments[w] = [];
        foreach (long off in offsets)
        {
            double pick = rnd.NextDouble();
            int w = pick < weights[0] ? 0 : pick < weights[0] + weights[1] ? 1 : 2;
            // A skewed terminal distribution: a few terminals are noisy.
            int term = (int)(Math.Pow(rnd.NextDouble(), 2.2) * terminals.Length);
            string terminal = terminals[term];
            long eventNs = dayStartNs + off;
            var t = DateTimeOffset.FromUnixTimeMilliseconds(eventNs / 1_000_000L);
            string level = levels[rnd.Next(10) < 7 ? 0 : 1];
            string msg = messages[rnd.Next(messages.Length)];
            int durationMs = (int)(60 + 80 * rnd.NextDouble() + (rnd.Next(100) == 0 ? 2000 * rnd.NextDouble() : 0));
            string time = t.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);

            if (!builders.TryGetValue((w, term), out SegmentBuilder? b))
            {
                b = new SegmentBuilder(attrNames);
                builders[(w, term)] = b;
            }
            values[0] = new AttrValueBox(SegmentFormat.TagJson, Encoding.UTF8.GetBytes(durationMs.ToString(CultureInfo.InvariantCulture)));
            values[1] = new AttrValueBox(SegmentFormat.TagString, Encoding.UTF8.GetBytes(level));
            values[2] = new AttrValueBox(SegmentFormat.TagString, Encoding.UTF8.GetBytes(msg));
            b.Add(true, eventNs, rnd.Next(1, 200_000), 0,
                Encoding.UTF8.GetBytes($"{date}T{time}Z [{level}] {terminal} app: {msg} after {durationMs} ms"), values);
            if (b.Count >= SegmentFormat.MaxRows)
            {
                segments[w].Add(b.Finish(terminal, Archive(terminal, date), "", "logs/app.log"));
            }
            written++;
        }
        foreach (((int w, int term), SegmentBuilder b) in builders)
        {
            if (b.Count > 0) segments[w].Add(b.Finish(terminals[term], Archive(terminals[term], date), "", "logs/app.log"));
        }

        for (int w = 0; w < workflows.Length; w++)
        {
            if (segments[w].Count == 0) continue;
            var header = new SegmentRequestHeader(request++, runs[(w, d)], "bench-agent", $"C{d:00000}", "/backup", workflows[w], 1, "bench");
            int[] keys = await catalog.KeysAsync(conn,
                [.. segments[w].Select(m => new SourceKey(m.Terminal, m.Archive, m.InnerArchive, m.File))], default);
            await catalog.EnsureMonthsAsync(conn, segments[w].Select(m => m.EventDay), default);
            long[] ids = await SegmentStore.NextIdsAsync(conn, segments[w].Count, default);
            await using var tx = await conn.BeginTransactionAsync();
            await SegmentStore.CopyAsync(conn, header, segments[w], ids, keys, start.AddDays(d + 1), default);
            await tx.CommitAsync();
        }
        if (d % 10 == 9) Console.Error.WriteLine($"  {written:N0} rows, {sw.Elapsed.TotalSeconds:F0} s");
    }
    Console.Error.WriteLine($"Loaded {written:N0} rows in {sw.Elapsed.TotalSeconds:F0} s.");

    // Summaries as fbmcp-w's default groupBy (terminal, day) would report them, from the per-minute rollup.
    sw.Restart();
    await new NpgsqlCommand("""
        INSERT INTO run_summaries (run_id, group_key, group_values, terminal, workflow, workflow_revision, config_hash,
                                   instance, cycle_id, matched, first_ts, last_ts, source, received_at)
        SELECT run_id, encode(sha256(convert_to(gv::text, 'UTF8')), 'hex'), gv, terminal, workflow, 1, 'bench',
               'bench-agent', 'C' || day, n, first_ts, last_ts, 'reporter', last_ts
        FROM (
            SELECT r.run_id, s.terminal, r.workflow, sum(r.n) AS n,
                   to_timestamp(min(r.minute) * 60) AS first_ts, to_timestamp(max(r.minute) * 60 + 59) AS last_ts,
                   to_char(to_timestamp(r.minute * 60) AT TIME ZONE 'UTC', 'YYYY-MM-DD') AS day,
                   jsonb_build_object('terminal', s.terminal,
                                      'day', to_char(to_timestamp(r.minute * 60) AT TIME ZONE 'UTC', 'YYYY-MM-DD')) AS gv
            FROM row_rollup_1m r JOIN sources s ON s.source_key = r.source_key
            GROUP BY r.run_id, s.terminal, r.workflow, to_char(to_timestamp(r.minute * 60) AT TIME ZONE 'UTC', 'YYYY-MM-DD')
        ) x
        """, conn) { CommandTimeout = 0 }.ExecuteNonQueryAsync();
    await new NpgsqlCommand("VACUUM ANALYZE", conn) { CommandTimeout = 0 }.ExecuteNonQueryAsync();
    Console.Error.WriteLine($"Summaries and statistics in {sw.Elapsed.TotalSeconds:F0} s.");
}

static string Archive(string terminal, string date) => $"/data/in/{terminal}_{date}.zip";

static async Task Report(FbmcpDbContext db, string connection, Options opt, DateTimeOffset end)
{
    await using var conn = new NpgsqlConnection(connection);
    await conn.OpenAsync();
    long rows = (long)(await new NpgsqlCommand("SELECT coalesce(sum(row_count), 0)::bigint FROM row_segments", conn).ExecuteScalarAsync())!;
    long summaries = (long)(await new NpgsqlCommand("SELECT count(*) FROM run_summaries", conn).ExecuteScalarAsync())!;
    string size = (string)(await new NpgsqlCommand("""
        SELECT pg_size_pretty(coalesce(sum(pg_total_relation_size(i.inhrelid)), 0))
        FROM pg_inherits i WHERE i.inhparent = 'row_segments'::regclass
        """, conn).ExecuteScalarAsync())!;
    string version = (string)(await new NpgsqlCommand("SHOW server_version", conn).ExecuteScalarAsync())!;

    var segments = new SegmentQuery(db, new SegmentCatalog(Microsoft.Extensions.Options.Options.Create(new IngestOptions())));
    var histograms = new RowHistogramService(segments);
    var series = new RowSeriesService(segments);
    var totals = new SummaryQueries(db);
    var search = new RowSearchService(segments);

    DateTimeOffset now = end.AddHours(-12);
    RowFilter Range(TimeSpan span, string? workflow = null) => new() { From = now - span, To = now, Workflow = workflow };

    var cases = new (string Level, string What, Func<Task<long>> Run)[]
    {
        ("Overview", $"Summary totals per day, {opt.Days} days, one workflow", async () =>
            (await totals.TotalsAsync(new SummaryFilter(null, "atm-errors", null, null, end.AddDays(-opt.Days), end), false, true, default)).Count),
        ("Overview", $"Summary totals per terminal, {opt.Days} days", async () =>
            (await totals.TotalsAsync(new SummaryFilter(null, null, null, null, end.AddDays(-opt.Days), end), true, false, default)).Count),
        ("Day", "Histogram, 24 h by workflow, 200 buckets", async () =>
            (await histograms.CountAsync(Range(TimeSpan.FromDays(1)), 200, HistogramSplit.Workflow, 8, default)).Total),
        ("Day", "Terminal ranking, 24 h (1 bucket, 20 series)", async () =>
            (await histograms.CountAsync(Range(TimeSpan.FromDays(1)), 1, HistogramSplit.Terminal, 20, default)).Total),
        ("Day", "Histogram, 24 h, one workflow", async () =>
            (await histograms.CountAsync(Range(TimeSpan.FromDays(1), "atm-errors"), 200, HistogramSplit.None, 8, default)).Total),
        ("Hour", "Histogram, 1 h by workflow", async () =>
            (await histograms.CountAsync(Range(TimeSpan.FromHours(1)), 200, HistogramSplit.Workflow, 8, default)).Total),
        ("Week", "Histogram, 7 d by workflow (if a range is drilled that wide)", async () =>
            (await histograms.CountAsync(Range(TimeSpan.FromDays(7)), 200, HistogramSplit.Workflow, 8, default)).Total),
        ("Values", "Series duration_ms, 24 h, 600 buckets", async () =>
            (await series.ReadAsync(Range(TimeSpan.FromDays(1)), "duration_ms", 600, default)).Total),
        ("Values", "Series duration_ms, 7 d, 600 buckets", async () =>
            (await series.ReadAsync(Range(TimeSpan.FromDays(7)), "duration_ms", 600, default)).Total),
        ("Rows", "Rows, 24 h, first page of 100 (with total)", async () =>
            (await search.SearchAsync(Range(TimeSpan.FromDays(1)), 1, 100, default)).Total),
        ("Rows", "Rows, 1 h, first page of 100 (with total)", async () =>
            (await search.SearchAsync(Range(TimeSpan.FromHours(1)), 1, 100, default)).Total),
    };

    var output = new StringBuilder();
    output.AppendLine(CultureInfo.InvariantCulture, $"PostgreSQL {version}; {rows:N0} rows over {opt.Days} days ({rows / Math.Max(1, opt.Days):N0} a day), {summaries:N0} summary rows; row_segments {size}.");
    output.AppendLine();
    output.AppendLine("| Level | Query | Rows covered | Median ms | Max ms |");
    output.AppendLine("|---|---|---:|---:|---:|");
    foreach (var (level, what, run) in cases)
    {
        long covered = await run(); // Warm-up: the first read fills the cache, like a second visitor.
        var times = new List<double>();
        for (int i = 0; i < opt.Runs; i++)
        {
            var sw = Stopwatch.StartNew();
            await run();
            times.Add(sw.Elapsed.TotalMilliseconds);
        }
        times.Sort();
        output.AppendLine(CultureInfo.InvariantCulture, $"| {level} | {what} | {covered:N0} | {times[times.Count / 2]:F0} | {times[^1]:F0} |");
    }
    Console.WriteLine(output);
}

internal sealed record Options(long Rows, int Days, string Server, bool Reuse, int Runs)
{
    public static Options Parse(string[] args)
    {
        string? Value(string name)
        {
            int i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }
        return new Options(
            long.Parse(Value("--rows") ?? "10000000", CultureInfo.InvariantCulture),
            int.Parse(Value("--days") ?? "90", CultureInfo.InvariantCulture),
            Value("--server") ?? Environment.GetEnvironmentVariable("FBMCPC_TEST_POSTGRES") ?? "Host=localhost",
            args.Contains("--reuse"),
            int.Parse(Value("--runs") ?? "5", CultureInfo.InvariantCulture));
    }
}
