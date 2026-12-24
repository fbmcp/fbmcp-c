# Reports

`GET /api/v1/reports` gives everything a top-down report of a date range needs, in one answer: a summary, the range broken into periods with the worst one examined closer, the issues, the worst and best terminals, and each chart with what stands out in it.

The numbers come only from pre-counted tables: summaries, category counts and rule summaries. It never reads rows, except for condition rules, whose cases are worked out from the stored values ([rules.md](rules.md)). fbmcp-query's `build_report` tool calls it.

## The query (role `viewer`)

| Parameter | Meaning |
|---|---|
| `workflow` | Required. One id, or 1-20 separated by commas |
| `from`, `to` | Required. UTC days (`yyyy-MM-dd`), both included. At most 366 days |
| `compareFrom`, `compareTo` | The range to compare with, both or neither. Default: as many days right before |
| `granularity` | `auto` (default), `day`, `week` or `month`. `auto` picks days up to 31 days, weeks up to 180, months above |
| `top` | How many terminals and category values each list holds (1-50, default 10) |

A summary counts when its events overlap the range, the same rule as `/summaries/totals`.

## The answer

`range` (resolved range, granularity, comparison), `coverage` (what the numbers stand on), `summary` (all workflows, then each with its rules), `periods` (one row per day, week or month, with `worst` and `best`), `drillDown` (the worst period closer), `issues` (sorted), `topCategories`, `terminals`, `charts` and `notes`.

- **`coverage`** holds the days with data, the first and last day, the days without a dated summary, the terminals checked, the terminals with no summaries in the range that had some in the comparison range, and `undatedMatched`.
- **`drillDown`** holds the worst `period`, why, its `parts` one granularity finer, its worst day, its top terminals and categories, and `finerNeedsRows` (true when the period is a single day).
- **`periods`** compare **matches per day with data** (`perDay`), not raw totals, so gaps do not make a range look better. `changePct` compares these rates with the comparison range and is null when the comparison rate is zero or unknown.
- **`terminals`** ranks `worst` (the highest `perDay`, at most half the terminals) and `best` (the lowest, leaving out the worst, and only terminals reported by at least half the median number of runs). A terminal's `perDay` divides by the days with data of the whole range, because a terminal with nothing found writes no summary. Each row also has its rule instances, failures and failure share.

### Issues

Issues use the workflow's attention thresholds or the portal's defaults, against the comparison range.

| Kind | When |
|---|---|
| `no_data` | A workflow has no summaries in the range. A workflow that only has rules counts by its rules' results: none in the range, but some in the comparison range |
| `workflow_events` | A workflow's matches per day rise well above the comparison's |
| `terminal_spike` | A terminal's matches rise well above its comparison rate, or it is new with many matches |
| `rule_failures` | The share of cases a rule calls a problem rises well above the comparison's, over enough of them |
| `rule_time` | Every case of the rule is a problem (an outage), and the time they lasted per day rises well above the comparison's |
| `rule_slow` | A rule's p95 rises well above the comparison's, over enough cases with a length |
| `category_growth` | A top category value's matches per day grow from above zero |
| `missing_days` | A workflow has data on some days of the range but not all |

Issues are sorted by kind, then by the biggest `ratio`; a null ratio means new since the comparison range and sorts first. Each issue has a `detail` sentence naming its numbers.

### Charts

`matches-over-time` (one series per workflow), `matches-per-period` (`matches` and `matches per day with data`), `categories-over-time` (the top 8 values of one category), `terminals-worst` (range and comparison), `rule-outcomes:{workflow}:{rule}` and `rule-p95:{workflow}`.

Charts over time have one point per period. A week or month point adds up its days; for `rule-p95` it is the highest daily p95. A `null` value means no data, which is not the same as zero. `facts` cover the non-null values: `points`, `total`, `mean`, `peak`, `low` and `outliers` (a point more than two standard deviations from the mean, when a series has at least five points).

## Errors

The query is refused with `400` when `workflow` is missing or unknown, a day is missing or out of order, a range is longer than 366 days, only one comparison bound is given, or `granularity` or `top` is out of bounds.
