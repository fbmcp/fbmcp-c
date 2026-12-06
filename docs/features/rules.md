# Rules

A rule answers a business question about a workflow's log lines: how long it takes from a start line to an end line (`duration`), or whether lines happened in order for one transaction (`sequence`). Counting lines is not a rule: the summaries and categories already count. fbmcp-w evaluates rules while it reads a run (fbmcp-w `docs/features/rules.md`); fbmcp-c stores what they found and serves it to the portal. The plan across all repositories is in daph's `docs/plans/workflow-rules.md`.

Code: `src/Fbmcp.Api.Core/Rules/` (the sketch, the summary input and the queries), `src/Fbmcp.Api.Core/Segments/` (rule segments) and `src/Fbmcp.Api/Operator/DataEndpoints.cs` (the API).

## What fbmcp-c receives

| What | Way in | Stored in |
|---|---|---|
| Rule rows: one per instance, its first line, with `outcome`, `failed_step`, `end_ts`, `duration_ms`, the step columns and the captures as attributes | `POST /ingest/segments`, the header naming the rule ([../segment-format.md](../segment-format.md)) | `row_segments` with `rule` set, and their rollups |
| Instances per minute and outcome, with duration statistics | the rule section of each rule segment | `rule_rollup_1m` |
| Rule summaries: per rule, outcome, terminal and UTC day | `run.result`'s `rules.summary` ([runs.md](runs.md)), or `POST /ingest/rules` ([ingest.md](ingest.md)) | `run_rule_summaries` |

fbmcp-w sends rule rows only for rules with `rows` (the default) and only when the workflow's report goes to fbmcp-c. Rule summaries come for every rule.

Both ways of sending summaries write the same row, keyed by (`run_id`, `rule`, `outcome`, `terminal`, `day`), so a summary sent twice is stored once (`RunStore.UpsertRuleSummaryAsync`). An invalid entry of `run.result` is skipped; an invalid row of `/ingest/rules` refuses the request.

## Rule rows next to match rows

Rule rows are rows like match rows, told apart by `rule`: '' for match rows, the rule's name for rule rows. Every row query takes `rule` and defaults to '', so a rule never changes what the portal shows for match rows ([row-queries.md](row-queries.md)). With `rule=<name>`, search, the histogram, the series and the numeric attributes work on the rule's rows: for example `GET /api/v1/rows?rule=payment&attrs={"outcome":"failed"}` lists the failed payments, and `GET /api/v1/rows/series?rule=payment&attr=duration_ms` charts their durations.

Rule rows do not add to a run's `row_count`; its rule summaries count them.

**Bookkeeping columns get no numeric rollups** (`src/Fbmcp.Api.Core/Segments/RuleColumns.cs`). A rule row's `end_ts`, and each step's `<step>_ms` and `<step>_line`, are numbers, but nobody charts them over time. They are not copied into `row_rollup_num_1m`, and `GET /rows/attrs?rule=` does not list them. `duration_ms`, the captures and the first line's own attributes keep their rollups.
- A `x_ms` or `x_line` column counts as a step's only when the segment also has `x_file`, so a capture named like `amount_ms` stays numeric.
- `GET /rows/series?rule=` still answers for a bookkeeping column, by decoding the rule's segments instead of reading rollups.
- Why: in an ingest of 47 archives with 9 rules, these columns made 660,000 of the 750,000 numeric rollup rows (190 MB of 212 MB).

## Durations and percentiles

Percentiles cannot be added up across runs, minutes or terminals. So every summary row and every rollup row keeps a **duration sketch**: a sparse histogram of whole milliseconds, stored as `{"b":[bucket,…],"n":[count,…]}` (`RuleSketch.cs`).

- Bucket `i` holds `ms` with `floor(ln(ms) / ln(1.02)) == i`; under 1 ms is bucket -1.
- Merging adds counts per bucket. fbmcp-c merges the sketches of every row in a group, in C#, and never stores a percentile.
- A percentile `q` is the bucket holding rank `ceil(q × count)`, read as `2 × 1.02^(i+1) / 2.02` (0 for bucket -1), then kept inside the exact minimum and maximum. It is within 1% of the true value.
- The bucket numbers must be fbmcp-w's: `RuleSketchTests` checks the same golden vectors as fbmcp-w's `DurationSketchTests`.

## Reading (role `viewer`)

Filters shared by the calls below: `workflow`, `rule`, `runId`, `terminal`, `outcome` (`completed`, `failed`, `timeout`, `abandoned`), `from`, `to`. Times are event times: when the instance's first step happened.

### `GET /api/v1/rules?workflow=`

The rules of the workflow's latest revision, in config order, with `name`, `kind` (`duration` or `sequence`; `sequence` when the config leaves it out), `description`, `within`, the `steps` (`name`, `mode`) and `hasResults`. A rule that has results but is no longer configured follows, with `inConfig` false and no kind. Without `workflow`, every workflow's rules.

### `GET /api/v1/rules/totals`

From `run_rule_summaries`. One row per rule, and per `workflow`, `day`, `terminal` and `outcome` when `by` names them (`workflow` is null without it, so two workflows' rules of the same name are added up) (comma-separated). Each row: `count` (instances), `runs`, `durations` (`count`, `min`, `avg`, `max`, `p50`, `p95`, `p99` in ms; null without a timed instance), `firstTs`, `lastTs`. A summary row is in `[from, to)` when its instances' starts overlap it, like categories.

### `GET /api/v1/rules/histogram`

From `rule_rollup_1m`. Instances per time bucket of their first step; `from` and `to` are required; `buckets` (1-2000, default 200); `by` `outcome` or `terminal`; `maxSeries` (1-20, default 8). The answer has the shape of the row histogram.

### `GET /api/v1/rules/durations`

From `rule_rollup_1m`. Per time bucket: `count`, `min`, `avg`, `max`, `p50`, `p95`, `p99` of the instances with a duration. `from` and `to` are required; `buckets` as above.

Both chart calls carry an ETag like the row charts ([row-queries.md](row-queries.md)).

**Buckets are at least a minute.** The rollups are per minute, and the rule charts never decode segments at the range's edges: a range edge inside a minute takes the whole minute. For finer charts of one rule, use the row histogram and series with `rule=`.

## Retention

`run_rule_summaries` goes with `Retention:SummariesDays` and with its run. `rule_rollup_1m` goes with its run (`RunResultsDays`) and with old minutes (`ReportRowsDays`). Rule rows are segments and go with their day partition ([retention.md](retention.md)).

## Rule tiles

AI-mode dashboards can hold two rule tiles: `ruleOutcomes` (instances per outcome over time) and `ruleDurations` (p50, p95 and p99 over time). Both need `workflow` and `rule` ([dashboards.md](dashboards.md)).
