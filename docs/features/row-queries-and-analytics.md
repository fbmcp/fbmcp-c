# Row Queries, Aggregations, and Analytical Engine

`fbmcp-c` serves interactive log/record search, chart rollups, Drain log-pattern clustering, structured analytical queries, summaries, categories, numeric measures, and workspace overview endpoints (`src/Fbmcp.Api/Operator/DataEndpoints.cs`, `HygieneEndpoints.cs`).

## Row Search, Histograms, Series, and Patterns

Implemented in `src/Fbmcp.Api.Core/Search/` (`SegmentQuery`, `RowSearchService`, `RowHistogramService`, `RowSeriesService`, `RowAttrsService`, `LogPatternService`, `DrainClusterer`) and cached via `ChartCache`:

- **Segment pruning**: `SegmentQuery` filters `row_segments` using partition pruning (`event_day`), time range (`ts_min`/`ts_max`), workflow/source indexes, and the GIN index on `tags` (`attr\u001fvalue`, `attr\u001e` for missing) before decompressing only matching segments.
- **Fast rollups**: `RowHistogramService` and `RowSeriesService` read `row_rollup_1m` and `row_rollup_num_1m` when filters allow, avoiding segment decompression.
- **Drain pattern clustering**: `LogPatternService` samples up to `2,000` matching rows (and an optional preceding baseline window of equal span) and clusters raw log lines into Drain templates (`DrainClusterer`).

| Method | Path | Permission | Description |
| --- | --- | --- | --- |
| `GET` | `/api/v1/rows` | `data.read` | Searches filtered detail rows across segments with pagination. |
| `GET` | `/api/v1/rows/{id}` | `data.read` | Fetches a single detail row by synthetic row ID (`(seg_id << 10) + pos`). |
| `GET` | `/api/v1/rows/histogram` | `data.read` | Returns bucketed row counts over time. |
| `GET` | `/api/v1/rows/series` | `data.read` | Returns numeric attribute time series (`count`, `min`, `max`, `sum`, `first`, `last`). |
| `GET` | `/api/v1/rows/attrs` | `data.read` | Lists discovered attribute keys and sample values for matching segments. |
| `GET` | `/api/v1/rows/patterns` | `data.read` | Groups sampled log lines into Drain templates with optional baseline comparison. |

## Analytical Query Engine (`POST /api/v1/query`)

Implemented in `src/Fbmcp.Api.Core/Query/` (`AnalyticalQuery`, `QueryValidator`, `PostgresFc2QueryEngine`):

- Executes structured multi-workflow analytical queries directly over `row_segments` (FC2 column payloads) without decompressing unused columns.
- Supports time windows (`from`, `to`, `bucket`), field filters (`op`, `value`, `values`, `min`, `max`, optional per-workflow scope), `groupBy`, `metrics` (`agg`, optional `alias` and `denominator`), `sortBy`, `desc`, `top`, pagination (`page`, `pageSize`), and cohort grouping.
- Invalid queries raise `QueryRefusedException` and return structured validation errors.

## Summaries, Categories, Measures, and Overview

| Method | Path | Permission | Service | Description |
| --- | --- | --- | --- | --- |
| `GET` | `/api/v1/overview` | `data.read` | `OverviewQueries` | Computes workspace/workflow volume, 24h vs baseline ratios, and attention signals using `DetectionSettingsService`. |
| `GET` | `/api/v1/summaries` | `data.read` | `SummaryQueries` | Lists per-run grouped summary rows from `run_summaries`. |
| `GET` | `/api/v1/summaries/totals` | `data.read` | `SummaryQueries` | Aggregates total matched counts and time bounds across runs. |
| `GET` | `/api/v1/categories` | `data.read` | `CategoryQueries` | Lists per-day category counts from `run_categories`. |
| `GET` | `/api/v1/categories/totals` | `data.read` | `CategoryQueries` | Aggregates category value totals over a date range. |
| `GET` | `/api/v1/measures` | `data.read` | `MeasureQueries` | Aggregates numeric measures per dimension value from `run_measures`. |
| `GET` | `/api/v1/measures/distribution` | `data.read` | `MeasureQueries` | Computes percentile/bucket distributions from stored measure sketches (`MeasureSketch`). |
| `GET` | `/api/v1/measures/changes` | `data.read` | `MeasureChanges` | Compares measure values across time periods to surface increases and drops. |
| `GET` | `/api/v1/measures/asof` | `data.read` | `AsOfTotals` | Computes historical as-of measure totals for dedupe workflows using `row_history`. |
| `POST` | `/api/v1/measures/join` | `data.read` | `SubjectJoin` | Joins measures across multiple workflows sharing a dataset subject field (`run_subject_dims`). |
