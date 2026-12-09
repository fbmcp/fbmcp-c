# Data flow: one log line, end to end

This page follows one matched log line from the agent to a chart in the portal. Each stage names the code that runs it.

```
fbmcp-w ─► POST /ingest/segments ─► IngestService ─► row_segments + row_rollup_1m + row_rollup_num_1m
fbmcp-w ─► POST /ingest/summaries ─► IngestService ─► run_summaries
fbmcp-w ─► POST /ingest/categories ─► IngestService ─► run_categories
fbmcp-w ─► POST /ingest/measures ─► IngestService ─► run_measures (groups sent again add up)
fbmcp-w ─► POST /ingest/segments (rule) ─► IngestService ─► row_segments (rule set) + rule_rollup_1m
fbmcp-w ─► run.result rules / POST /ingest/rules ─► run_rule_summaries
daph    ─► GET /api/v1/summaries/totals    ◄── run_summaries            (overview: per day)
daph    ─► GET /api/v1/categories/totals   ◄── run_categories           (overview: per category value)
daph    ─► GET /api/v1/measures            ◄── run_measures             (measures and breakdown: per dimension value)
daph    ─► GET /api/v1/rules/totals        ◄── run_rule_summaries       (rules: counts and percentiles)
daph    ─► GET /api/v1/rules/histogram     ◄── rule_rollup_1m           (rules: per minute or wider)
daph    ─► GET /api/v1/rows/histogram      ◄── row_rollup_1m (+ edges decoded)   (drill into a day)
daph    ─► GET /api/v1/rows?attrs=...      ◄── row_segments, decoded     (the rows themselves)
```

## 1. What comes in

The workflow `atm-errors` runs as a cycle on agent `lab-01`. fbmp matched this line in `logs/app.log` inside `/data/in/a.zip`:

```
2026-11-30T10:00:00.000Z [ERROR] T42 app: dispense failure after 85 ms
```

fbmcp-w's row for it, in the JSON shape `/ingest/rows` accepts (fbmcp-w itself encodes the same values straight into a segment):

```json
{"instance":"lab-01","cycle_id":"C00042","backup_dir":"/backup","workflow":"atm-errors","workflow_revision":3,
 "config_hash":"9f2c...","run_id":"01JDXQ4M8Z3K6R2T5V7W9Y0A1B","terminal":"T42","archive":"/data/in/a.zip",
 "file":"logs/app.log","line":1207,"raw":"2026-11-30T10:00:00.000Z [ERROR] T42 app: dispense failure after 85 ms",
 "event_ts":1796032800000000000,"event_date":"2026-11-30","event_time":"10:00:00.000","inner_archive":"",
 "level":"ERROR","msg":"dispense failure","duration_ms":"85"}
```

`level`, `msg` and `duration_ms` are not standard columns, so they are attributes.

## 2. The agent builds a segment

fbmcp-w groups rows by source (T42, `/data/in/a.zip`, no inner archive, `logs/app.log`) and UTC day (2026-11-30), up to 1,000 per segment. Our row is one of them. In the segment:

- its time is stored as a delta from the previous row's time, its line number as a delta from the previous line;
- `level`, `msg` and `duration_ms` appear in the raw line, so each is stored as a slice: (offset 26, length 5), (offset 42, length 16) and (offset 65, length 2);
- the metadata records `ts_min`/`ts_max` of the segment, the value set `level = {ERROR, WARN}`, one more row in minute 29,933,880, and a numeric entry for `duration_ms` in that minute (count, min, max, sum, first, last).

The columns are compressed with zstd. Up to 16 segments make one request, numbered by `request`, with a CRC-32C at the end. See [segment-format.md](segment-format.md).

## 3. fbmcp-c accepts the request

`POST /ingest/segments` with the agent's token:

1. `AgentTokenHandler` hashes the token and finds agent `lab-01` (cached for 15 s).
2. `SegmentRequest.Read` checks the magic, the CRC and every length, and parses only the metadata (`src/Fbmcp.Api.Core/Segments/Segment.cs:269`). The compressed columns are not opened.
3. The header's `instance` must be `lab-01`.
4. `RunStore.EnsureExistsAsync` inserts run `01JDXQ...` if new, as `origin = cycle` (it has a `cycle_id`), status `unknown`.
5. `SegmentCatalog` returns the source key of (T42, `/data/in/a.zip`, "", `logs/app.log`), and makes sure partition `row_segments_p20261130` exists (creating all of November if not).
6. In one transaction: `ingest_requests` gets (`01JDXQ...`, `segments`, request) or the request is a duplicate and nothing more happens; `COPY` writes the segments, the minute counts and the numeric entries; `runs.row_count` grows.
7. The store's version changes, so cached chart answers expire.

The answer is `204 No Content`.

## 4. What is stored

| Table | Row |
|---|---|
| `row_segments_p20261130` | One segment: run, workflow, source key, `row_count`, `ts_min`/`ts_max`, `attrs`, `tags` (e.g. `level␟ERROR`, where ␟ stands for U+001F), `data` (compressed). |
| `row_rollup_1m` | (run, `atm-errors`, source key, minute 29,933,880, n). |
| `row_rollup_num_1m` | (run, `atm-errors`, source key, `duration_ms`, minute 29,933,880, n, min, max, sum, first, last). |

Our row's id is `seg_id × 1024 + position`.

## 5. The summary arrives

fbmdr's `http` reporter posts the run's summary rows to `/ingest/summaries`. The row for T42 on 2026-11-30 becomes one `run_summaries` row with `group_values = {"day":"2026-11-30","terminal":"T42"}` ([features/summaries.md](features/summaries.md)).

A workflow that counts categories does the same for its category values. fbmcp-w derives the value per row (here, the exception signature `System.TimeoutException`), adds it to the row as an attribute, and posts the per-day counts to `/ingest/categories`. They become `run_categories` rows ([features/categories.md](features/categories.md)).

## 6. The portal reads it back

| The user looks at | Request | Read from |
|---|---|---|
| Matches per day, last 30 days | `GET /api/v1/summaries/totals?workflow=atm-errors&by=day&from=...&to=...` | `run_summaries`, grouped in SQL |
| Exception signatures per day | `GET /api/v1/categories/totals?workflow=atm-errors&name=exception&by=day&from=...&to=...` | `run_categories`, grouped in SQL |
| 30 Nov, per terminal | `GET /api/v1/rows/histogram?workflow=atm-errors&from=2026-11-30T00:00Z&to=2026-12-01T00:00Z&by=terminal&buckets=200` | `row_rollup_1m` for whole minutes; 600-second buckets, epoch-aligned |
| `duration_ms` over the day | `GET /api/v1/rows/series?...&attr=duration_ms&buckets=400` | `row_rollup_num_1m` |
| The ERROR rows of T42 | `GET /api/v1/rows?terminal=T42&attrs={"level":"ERROR"}&from=...&to=...` | Segments whose `tags` contain `level␟ERROR`, decoded newest first |
| Our one row | `GET /api/v1/rows/{id}` | One segment, decoded |

The histogram answer carries an `ETag`. When the portal asks again and no rows were stored since, it gets `304 Not Modified`.

## What goes out

- To the portal: JSON pages of rows, a few hundred numbers per chart, summary totals, and SSE streams.
- To the agent: nothing about rows. Ingest answers only 204, 400 or 403.
