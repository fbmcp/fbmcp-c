# Measures

fbmcp-w adds up a dataset's `measure` and `dimension` fields while it reads the rows (fbmcp-w docs/features/measures.md). fbmcp-c stores them in `run_measures` and serves them to the portal (the Measures and Breakdown panels) and to fbmcp-query (`measure_stats`).

## Ingest

`POST /ingest/measures` takes `{"request": n, "rows": [...]}` with the agent's token (`IngestService.IngestMeasuresAsync`).

- **Rows.** Each row names a run, a UTC `day` (`""` without a time), a `dimension` (`""` for every row, `@source` for the row's terminal), a `value`, a `measure` (`""` for the row count), and `n`. A measure row also has `invalid`, `sum`, `min`, `max` and a `sketch`.
- **Validation.** A row is refused (400) when:
  - a dimension or measure name is longer than 128 characters;
  - a count is negative;
  - a value is given without a dimension;
  - the sketch does not hold exactly `n` values.

  Values longer than 512 characters are cut.
- **Merging.** fbmcp-w may send a group more than once: it flushes its groups to keep its memory bounded. A group that is already stored is added to: counts and sums add up, min and max widen, and the sketches merge (`MeasureInput.Merge`).
- **Retries.** Because each request adds to what is stored, a request number is stored once (`ingest_requests`, kind `measures`). A retried request answers 204 and changes nothing.
- **Serializing.** Requests of one run are serialized by the run's row lock (`RunStore.EnsureLockedAsync`), so two requests never merge the same group at once.

## The sketch

`MeasureSketch` (`src/Fbmcp.Api.Core/Measures/MeasureSketch.cs`) is a copy of fbmcp-w's `ValueSketch`, and both test suites assert the same JSON.

- **Exact form.** It keeps every distinct value with its count, up to 64 values: `{"v":[…],"n":[…]}`.
- **Bucket form.** Past that it keeps signed 1% log buckets: `{"b","n","nb","nn","z"}`.
- **Quantiles.** The value of rank `ceil(q × count)`. Quantiles are exact in the exact form and within 1% in the bucket form.

## Reading

Both endpoints need the viewer role. They take one `workflow` and a `dimension` and a `measure`, which are empty by default.

- **Days.** `from` and `to` are UTC days, with `to` exclusive. With either of them, rows without a time are left out.
- **Personal fields.** A dimension or measure that the workflow's dataset marks personal *now* is refused with 400. Measures stored before the field became personal are therefore never shown.

### `GET /api/v1/measures`

This endpoint returns one row per dimension value with `n`, `invalid`, `sum`, `mean`, `min`, `max`, `p50`, `p90` and `runs`, one page at a time (`MeasureQueries.TopAsync`).

- **Every value.** Every value is listed, with no cap and no "other". Grouping, sorting and paging happen in Postgres.
- **Quantiles.** Quantiles are read only for the values on the page, from their merged sketches.
- **Sorting.** `sort` is `n` (the default), `sum`, `mean`, `min`, `max` or `value`. `desc` is true by default, except for `value`.
- **Search.** `search` keeps the values that contain it, case ignored.
- **Row counts.** With `measure` empty, `n` is the number of rows and `mean` is null.

### `GET /api/v1/measures/distribution`

This endpoint returns the spread of one `value`: its totals, `p10` to `p90`, `exact`, and `points` (value and count, ascending). The points are exact values, or each bucket's value.

- A value with no rows answers 404.
- `measure` is required here, because a row count has no spread.

## Deletion

- **Runs.** `run_measures` rows belong to a run, so deleting the run deletes them.
- **Snapshots.**
  - A snapshot commit deletes the measures of the older runs ([datasets.md](datasets.md)).
  - An abort deletes the run's own measures.
  - The cleanup job also deletes measures that reached an aborted or superseded run late.
- **Retention.** `Retention:SummariesDays` deletes them by `received_at` ([retention.md](retention.md)).
