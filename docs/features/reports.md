# Reports

`GET /api/v1/reports` gives everything a top-down report of a date range needs, in one answer. It starts with a summary,
then breaks the range into periods and looks closer at the worst one. It also lists the issues, the worst and best
terminals, and the data for each chart along with what stands out in it.

The numbers come only from pre-counted tables: summaries ([summaries.md](summaries.md)), category counts
([categories.md](categories.md)) and rule summaries ([rules.md](rules.md)). It never reads rows.

fbmcp-query's `build_report` MCP tool calls it (fbmcp-ai `mcp/fbmcp-query/docs/tools.md`).

Code:

- `src/Fbmcp.Api.Core/Reports/ReportService.cs` builds the report.
- `ReportQueries.cs` holds the SQL.
- `ReportMath.cs` holds the arithmetic, without the database.
- `ReportModel.cs` holds the answer's shape.
- The endpoint is `GetReport` in `src/Fbmcp.Api/Operator/DataEndpoints.cs`.

## The query (role `viewer`)

| Parameter | Meaning |
|---|---|
| `workflow` | Required. One workflow id, or 1-20 separated by commas. Unknown ids are refused |
| `from`, `to` | Required. UTC calendar days (`yyyy-MM-dd`), both included. At most 366 days |
| `compareFrom`, `compareTo` | The range to compare with, both or neither. Default: as many days as the range, right before it |
| `granularity` | `auto` (default), `day`, `week` or `month`. `auto` picks days up to 31 days, weeks up to 180 and months above that |
| `top` | How many terminals and category values each list holds (1-50, default 10) |

```
GET /api/v1/reports?workflow=atm-errors&from=2026-11-01&to=2026-11-30
```

A summary counts when its events overlap the range, the same rule as `/summaries/totals`. Summaries are per terminal and
UTC day, so a report of whole days counts the same matches as `count_matches` on the same days.

## The answer, top to bottom

| Field | What it holds |
|---|---|
| `range` | The resolved range, the granularity and the comparison range |
| `coverage` | The data the numbers stand on (see below) |
| `summary` | All the workflows together, then each workflow with its rules, all against the comparison range. `issues` is the number of issues |
| `periods` | One row per day, week or month, clipped to the range. `worst` and `best` mark the periods with the highest and lowest matches per day with data |
| `drillDown` | The worst period up close (see below) |
| `issues` | What stands out, sorted (see below) |
| `topCategories` | The top category values, with their matches in the comparison range |
| `terminals` | The worst and best terminals (see below) |
| `charts` | One entry per chart: `x`, its series, and each series' `facts` |
| `notes` | Plain sentences about the data, such as summaries without a day or an empty comparison range |

`coverage` holds:

- `daysWithData`, `firstDay` and `lastDay`.
- `missingDayCount` and `missingDays`: the days without any dated summary, as spans of consecutive days (`from`, `to`).
- `terminalsChecked`.
- `terminalsWithoutSummaries` (up to 50) and `terminalsWithoutSummariesCount`: terminals that had summaries in the comparison range but have none in the range.
  With `day` in `groupBy`, a terminal checked and found clean writes no summary. So these terminals were either not checked or checked and clean; the report cannot tell which.
- `undatedMatched`: matches from summaries without a day group. They count in the totals only.

`drillDown` holds:

- `period`: the worst period.
- `reason`: why it is the worst.
- `parts` and `partsGranularity`: the period one level finer: a month's weeks or a week's days, with the worst and best marked. A day has no parts.
- `worstDay`: the day of the period with the most matches. A look below a day starts there.
- `topTerminals` and `topCategories` of that period.
- `finerNeedsRows`: true when the period is a single day. Going below a day needs the row endpoints (`/rows/histogram`, `/rules/histogram`), which are slower.

### Per day with data

Gaps in the data would make plain totals unfair. A range where agents were offline for a week would look better than it was.

- So the report compares **matches per day with data** (`perDay`): matched divided by the days that have dated summaries.
- `changePct` compares these rates between the range and the comparison range.
- It is null when the comparison rate is zero or unknown.
- Changes are computed from exact rates, then rounded.

### Worst and best terminals

A terminal's `perDay` divides its matches by the days with data of the **whole range**, not by the terminal's own days. The reason:

- With `day` in `groupBy`, fbmcp-w writes no row for a terminal with nothing found that day.
- So a terminal's own days count only the days with matches.
- Dividing by those days would make a terminal that matched once look as bad as one that matched every day.

Two more fields give context:

- `activeDays`: the days the terminal itself has dated summaries.
- `runs`: the runs that reported it.

The lists:

- `worst`: the highest `perDay` among terminals with matches, at most half the terminals, so a small fleet still has a best list.
- `best`: the lowest `perDay`, leaving out the worst ones.
  - Only terminals reported by at least `minRunsForBest` runs (half the median) count. Terminals checked less often would otherwise look best.
  - Terminals without any summary in the range are never ranked. Those seen in the comparison range are in `coverage.terminalsWithoutSummaries`.
- Each row also has its rule instances, failures (failed plus timed out) and failure share.
- Failure shares (0-1) have 4 decimals everywhere in the report, so 20 of 6,182 is 0.0032, not 0.

### Issues

Issues use the workflow's attention thresholds (`PUT /workflows/{id}/thresholds`) or the portal's defaults. These are
the Overview's signals (daph `overview/attention.ts`), applied to the range against the comparison range, with the same
rules about a comparison value of zero.

| Kind | When |
|---|---|
| `no_data` | A workflow has no summaries in the range |
| `workflow_events` | A workflow's matches per day are at least `eventsRatio` times the comparison's and `eventsMinExtra` more. Needs matches in the comparison range |
| `terminal_spike` | A terminal's matches per day in a workflow are at least `terminalRatio` times its comparison rate and `terminalMinExtra` more, or new with that many (up to 20 per workflow). Needs data of the workflow in the comparison range |
| `rule_failures` | A rule has at least `failMin` failures, and a failure share at least `failRatio` times the comparison's. A comparison share of zero, or no comparison data, counts as new |
| `rule_slow` | A rule's p95 is at least `slowRatio` times the comparison's, over at least `slowMin` timed flows |
| `category_growth` | A top category value's matches per day grew by `eventsRatio` and `eventsMinExtra`, from a value above zero (the thresholds of the one workflow, or the defaults for a set) |
| `missing_days` | A workflow has data on some days of the range but not all |

How issues are ordered and described:

- They are sorted by kind, in the order of the table.
- Within a kind, the biggest `ratio` comes first. A null ratio means new since the comparison range, and it sorts first of all.
- Each issue has a `detail` sentence that names its numbers.

### Charts

| `id` | Kind | Series |
|---|---|---|
| `matches-over-time` | line | One per workflow, plus `all workflows` for a set |
| `matches-per-period` | bar | `matches` and `matches per day with data` |
| `categories-over-time` | stacked | The top 8 values of one category (the one of the top value; a match counts once per category name, so names are not mixed). The other values are left out, not added up |
| `terminals-worst` | ranking | `range` and `comparison range` per worst terminal |
| `rule-outcomes:{workflow}:{rule}` | stacked | One per outcome |
| `rule-p95:{workflow}` | line | One per timed rule, p95 in ms |

How values and facts work:

- Charts over time have one point per period: a day in a daily report, a week or a month otherwise. A year of daily
  points per series would make the answer too big for a model to read.
- A week or month point adds up its days. For `rule-p95`, it is the highest daily p95 of the period, because
  percentiles do not add up.
- A value of `null` means no data in that day or period, which is not the same as zero.
- `facts` cover the non-null values: `points`, `total`, `mean`, `peak`, `low` and `outliers`.
- An outlier is a point more than two standard deviations from the mean. Outliers are looked for only when a series has at least five points.
- The writer of a report quotes these facts instead of working the numbers out.

## Errors

The query is refused with `400` and a validation problem in these cases:

- `workflow` is missing or names an unknown workflow.
- A day is missing, or `from` is after `to`.
- A range is longer than 366 days.
- Only one of `compareFrom` and `compareTo` is given.
- `granularity` or `top` is out of bounds.
