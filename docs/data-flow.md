# Data flow: one log line, end to end

One matched log line from the agent to a chart in the portal.

```
fbmcp-w ─► POST /ingest/segments ─► row_segments + row_rollup_1m + row_rollup_num_1m
fbmcp-w ─► POST /ingest/summaries ─► run_summaries
fbmcp-w ─► POST /ingest/categories ─► run_categories
fbmcp-w ─► POST /ingest/measures ─► run_measures
fbmcp-w ─► POST /ingest/segments (rule) ─► row_segments (rule set) + rule_rollup_1m
fbmcp-w ─► run.result rules / POST /ingest/rules ─► run_rule_summaries
daph    ─► GET /api/v1/summaries/totals  ◄── run_summaries
daph    ─► GET /api/v1/categories/totals ◄── run_categories
daph    ─► GET /api/v1/measures          ◄── run_measures
daph    ─► GET /api/v1/rules/*           ◄── run_rule_summaries, rule_rollup_1m
daph    ─► GET /api/v1/rows/histogram    ◄── row_rollup_1m
daph    ─► GET /api/v1/rows              ◄── row_segments, decoded
```

## 1. The agent builds a segment

fbmcp-w groups matched rows by source (terminal, archive, inner archive, file) and UTC day, up to 1,000 per segment. Row times are stored as deltas, line numbers as deltas, and an attribute whose text appears in the raw line as an offset and length. The metadata records the time span, the value sets of small attributes, rows per minute, and per numeric attribute and minute the count, min, max, sum, first and last value. Columns are compressed with zstd ([segment-format.md](segment-format.md)).

## 2. fbmcp-c stores it

`POST /ingest/segments` with the agent's token:

1. The token identifies the agent.
2. The magic, CRC, header and lengths are checked; only the metadata is parsed.
3. The run is created if new; the source key and day partition are resolved.
4. In one transaction the request number is claimed, the segments and rollups are written, and the run's row count grows.
5. The store's version changes, so cached chart answers expire.

The answer is `204 No Content`.

## 3. What is stored

| Table | Holds |
|---|---|
| `row_segments_pyyyyMMdd` | One segment: run, workflow, source, row count, time span, attribute value sets and tags, compressed columns. |
| `row_rollup_1m` | Rows per run, workflow, source and minute. |
| `row_rollup_num_1m` | Per numeric attribute and minute: count, min, max, sum, first and last value. |

A row's id is `seg_id × 1024 + position`.

## 4. The portal reads it back

| View | Read from |
|---|---|
| Matches and categories over time | `run_summaries`, `run_categories` |
| Measures and breakdown | `run_measures` |
| Rule counts and percentiles | `run_rule_summaries`, `rule_rollup_1m` |
| Charts over time | `row_rollup_1m`, `row_rollup_num_1m` |
| The rows themselves | `row_segments`, decoded |

Chart answers carry an `ETag`. When the portal asks again and no rows were stored since, it gets `304 Not Modified`.
