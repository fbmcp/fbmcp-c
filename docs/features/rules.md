# Rules

A rule answers a business question about a workflow's log lines: how long it takes from a start line to an end line (`duration`), or whether lines happened in order for one transaction (`sequence`). Counting lines is not a rule. The agent evaluates these while it reads a run; fbmcp-c stores what they found and serves it to the portal.

A third kind, `condition`, says when a stored value was outside its limits. The agent does not evaluate it: fbmcp-c does.

## Condition rules

They live in `rules.conditions` of the workflow config (fields: fbmcp-w's `docs/features/rules.md`). Nothing is stored for them: `ConditionCases` works the cases out from the stored rows when they are read, over the whole history, and keeps the answer in memory until rows arrive or the config changes. So a new or changed rule covers past data at once, and a case may span runs.

- `ConditionRule` is a pure function: one number per bucket in, cases out.
- A bucket without data is never zero. It counts as `missing` inside a case; more than 3 in a row end the case.
- `usual` is the median of the `usualDays` before the bucket. `lastYear` is the same date a year earlier.
- A case that the data does not see the end of is `open`, and means the same as a finished one.
- Totals, the overview and reports read them in the same shape as the other rules.

## What fbmcp-c receives

| What | Way in | Stored in |
|---|---|---|
| Rule rows: one per instance, its first line, with `outcome`, `failed_step`, `end_ts`, `duration_ms`, the step columns and the captures as attributes | `POST /ingest/segments`, the header naming the rule ([segment-format.md](../segment-format.md)) | `row_segments` with `rule` set, and their rollups |
| Instances per minute and outcome, with duration statistics | the rule section of each rule segment | `rule_rollup_1m` |
| Rule summaries: per rule, outcome, terminal and UTC day | `run.result`'s `rules.summary` ([runs.md](runs.md)), or `POST /ingest/rules` ([ingest.md](ingest.md)) | `run_rule_summaries` |

The agent sends rule rows only for rules with `rows` (the default) and only when the workflow's report goes to fbmcp-c. Rule summaries come for every rule. Both ways of sending summaries write the same row, keyed by (`run_id`, `rule`, `outcome`, `terminal`, `day`). An invalid entry of `run.result` is skipped; an invalid row of `/ingest/rules` refuses the request.

## Rule rows next to match rows

Rule rows are told apart by `rule`: `''` for match rows, the rule's name for rule rows. Every row query takes `rule` and defaults to `''`, so a rule never changes what the portal shows for match rows. With `rule=<name>`, search, the histogram, the series and the numeric attributes work on the rule's rows. Rule rows do not add to a run's `row_count`; its rule summaries count them.

**Bookkeeping columns get no numeric rollups.** A rule row's `end_ts`, and each step's `<step>_ms` and `<step>_line`, are not copied into `row_rollup_num_1m`, and `GET /rows/attrs?rule=` does not list them. `duration_ms`, the captures and the first line's own attributes keep their rollups.

- A `x_ms` or `x_line` column counts as a step's only when the segment also has `x_file`, so a capture named like `amount_ms` stays numeric.
- `GET /rows/series?rule=` still answers for a bookkeeping column, by decoding the rule's segments.

## Durations and percentiles

Percentiles cannot be added up, so every summary and rollup row keeps a **duration sketch**: a sparse histogram of whole milliseconds, `{"b":[bucket,…],"n":[count,…]}`.

- Bucket `i` holds `ms` with `floor(ln(ms) / ln(1.02)) == i`; under 1 ms is bucket -1.
- Merging adds counts per bucket; fbmcp-c never stores a percentile.
- A percentile `q` is the bucket holding rank `ceil(q × count)`, read as `2 × 1.02^(i+1) / 2.02` (0 for bucket -1), kept inside the exact minimum and maximum. It is within 1% of the true value.

## Reading (role `viewer`)

Filters: `workflow`, `rule`, `runId`, `terminal`, `outcome` (`completed`, `failed`, `timeout`, `abandoned`, `open`), `from`, `to`. Times are when the instance's first step happened.

### `GET /api/v1/rules?workflow=`

The rules of the latest revision, in config order, with `name`, `kind`, `description`, `within`, `steps`, `hasResults`, `display` (with every default filled in), `condition` for a condition rule, and `filterFields`: what its results can be filtered by. A rule with results that is no longer configured follows, with `inConfig` false. Without `workflow`, every workflow's rules.

### `GET /api/v1/rules/results?workflow=&rule=`

One rule's whole answer, the same shape for every kind: `total` and `groups` (cases, outcomes, `totalMs`, `badMs`, median and longest, watched and affected buckets, `impact`), `trend` per day, week or month, and `items`, the newest cases. `from`, `to`, `terminal` and `filters` narrow it; `items` and `groups` set how many. A case that touches the range counts, with only its time inside. A filter on a field the rule does not have is a 400, never ignored.

### `POST /api/v1/rules/preview` (role `operator`)

`{ "workflow", "condition" }`: what a condition rule would find in the stored rows, before it is saved. Nothing is stored.

### `GET /api/v1/rules/totals`

From `run_rule_summaries`: one row per rule, and per `workflow`, `day`, `terminal` and `outcome` when `by` names them. Each row has `count`, `runs`, `durations` (`count`, `min`, `avg`, `max`, `p50`, `p95`, `p99`; null without a timed instance), `firstTs` and `lastTs`.

### `GET /api/v1/rules/histogram`

From `rule_rollup_1m`: instances per time bucket of their first step. `buckets` (1-2000, default 200), `by` `outcome` or `terminal`, `maxSeries` (1-20, default 8). Same shape as the row histogram.

### `GET /api/v1/rules/durations`

From `rule_rollup_1m`: per bucket, `count`, `min`, `avg`, `max`, `p50`, `p95` and `p99` of the instances with a duration.

Both chart calls carry an ETag. Buckets are at least a minute, and the rule charts never decode segments at the range edges: a range edge inside a minute takes the whole minute. For finer charts, use the row histogram and series with `rule=`.

## Retention

`run_rule_summaries` goes with `Retention:SummariesDays` and with its run. `rule_rollup_1m` goes with its run and with old minutes. Rule rows are segments and go with their day partition ([retention.md](retention.md)).
