# Benchmarks

`bench/Fbmcp.Api.Bench` loads generated rows into a throwaway database (`fbmcpc_bench`) and times the queries the portal makes at each drill-down level, through the same services the API uses.

> **Status: the benchmark does not build today.** It was written for the old `report_rows` table, which the `Segments` migration dropped. It still `COPY`s into `report_rows` (`bench/Fbmcp.Api.Bench/Program.cs:97`) and constructs the search services from a `FbmcpDbContext`, while they now take a `SegmentQuery` (`Program.cs:185`). `dotnet build` of the solution fails on it (error CS1503) until it is ported to segments. No numbers in this repository describe the current segment store.

## What it measures (once ported)

1. **Load.** One agent, three workflows (`atm-errors`, `network-timeouts`, `printer-faults`, weighted 45/40/15), 200 terminals with a skewed distribution, more rows by day than by night, one run per workflow and day. Each row has `level`, `msg` and a numeric `duration_ms` attribute. Summaries per terminal and day are derived from the rows; then `VACUUM ANALYZE`.
2. **Queries**, each run once to warm the cache, then `--runs` times:

| Level | Query |
|---|---|
| Overview | Summary totals per day for one workflow; per terminal over all days. |
| Day | Histogram of 24 h by workflow (200 buckets); terminal ranking (1 bucket, 20 series); one workflow. |
| Hour | Histogram of 1 h by workflow. |
| Week | Histogram of 7 days by workflow. |
| Values | Series of `duration_ms`, 24 h and 7 days, 600 buckets. |
| Rows | First page of 100 rows with total, 24 h and 1 h. |

## Output

A Markdown table on stdout: level, query, rows covered (the answer's total), median ms, max ms. The first line names the PostgreSQL version, the row count, rows per day, summary rows and the table size. Median shows the usual latency of a warm query; max shows the worst of the runs.

## Running it

```sh
dotnet run -c Release --project bench/Fbmcp.Api.Bench -- --rows 10000000 --days 90
```

| Option | Default | Meaning |
|---|---|---|
| `--rows N` | 10,000,000 | Rows to load, spread evenly over the days. |
| `--days D` | 90 | Days back from tomorrow (UTC). |
| `--server` | `FBMCPC_TEST_POSTGRES` or `Host=localhost` | Npgsql connection string of the server. |
| `--reuse` | off | Keep the loaded database and only run the queries. |
| `--runs` | 5 | Timed runs per query. |

Without `--reuse`, the `fbmcpc_bench` database is dropped and created again.
