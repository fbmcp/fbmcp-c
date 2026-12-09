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

This endpoint returns one row per dimension value with `n`, `invalid`, `sum`, `mean`, `min`, `max`, `p10`, `p50`, `p90` and `runs`, one page at a time (`MeasureQueries.TopAsync`).

- **Every value.** Every value is listed, with no cap and no "other". Grouping, sorting and paging happen in Postgres.
- **Quantiles.** Quantiles are read only for the values on the page, from their merged sketches.
- **Sorting.** `sort` is `n` (the default), `sum`, `mean`, `min`, `max` or `value`. `desc` is true by default, except for `value`.
- **Search.** `search` keeps the values that contain it, case ignored.
- **Row counts.** With `measure` empty, `n` is the number of rows and `mean` is null.

### `GET /api/v1/measures/distribution`

This endpoint returns the spread of one `value`: its totals, `p10` to `p90`, `exact`, and `points` (value and count, ascending). The points are exact values, or each bucket's value.

- A value with no rows answers 404.
- `measure` is required here, because a row count has no spread.

### `GET /api/v1/measures/changes`

What changed between a snapshot workflow's current export and the one it replaced (`MeasureChanges.ListAsync`), from the digest kept at the commit ([datasets.md](datasets.md#snapshots)). It takes one `workflow`, `minRows` (default 10) and `limit` (1-100, default 20).

- **`previous` and `current`.** Each export's run, when it committed (`at`) and its `rows`. `previous` is null until a second export has committed; `items` is then empty.
- **`items`.** One per dimension value and measure, with `beforeN`, `beforeMean`, `afterN` and `afterMean` (means are null for the row count, measure ""). A side is null when the value was not in that export, for example a new school.
- **What is listed.** A row count whose change is at least `minRows` rows; a measure's mean when both exports have at least `minRows` rows of it. Every row together (dimension "") is listed too, for the overall average.
- **Order.** By `score`, the relative change: the change in rows over the rows before, or the change in mean over the mean before. Largest first, at most `limit`.
- **Personal fields** are left out, whatever is asked.

### `POST /api/v1/measures/join`

Workflows side by side by subject (`SubjectJoin.JoinAsync`): one row per student, one value per column, so "do students with good grades have incidents?" can be answered across `school-grades` and `school-incidents`. It is a POST only because the columns are a list; it reads and changes nothing. Role: viewer.

Request:

```json
{"columns":[
   {"name":"grade","workflow":"school-grades","kind":"mean","field":"grade"},
   {"name":"incidents","workflow":"school-incidents","kind":"count"},
   {"name":"sex","workflow":"school-students","kind":"dimension","field":"sex"}],
 "from":"2025-09-01","to":"2026-07-01","sort":"grade","desc":true,"page":1,"pageSize":100}
```

- **Columns.** 1-8. `kind` is `mean`, `sum`, `min` or `max` of the measure in `field`, `count` (the subject's rows; no `field`), or `dimension` (the value of the dimension in `field`). `name` is the key in each row's `values` (default `workflow.kind.field`) and must be unique.
- **Subject.** Every workflow needs `dataset.subject.field`, and it must be the same field name in all of them (400 otherwise). Subjects are joined by their value, as text.
- **Days.** `from` and `to` work like on `/measures`: UTC days, `to` exclusive, rows without a time left out.
- **Sort and paging.** `sort` is `subject` (default) or a column name; subjects without a value sort last. `desc` is false by default. `pageSize` is 1-500 (default 100).
- **Personal fields.** A column on a personal field, or a personal subject field, is refused with 400.
- **Group by.** `groupBy` is the name of a `dimension` column (400 otherwise). The answer then has `groups`, one per value of that dimension (the subjects without one last, `value` null), and `overall` for every subject. Each holds `subjects` and, per numeric column, `n`, `mean`, `median`, `min` and `max` of the subjects' values (null when none has a number). This is how "how does one student compare with their school, their classroom and everyone" is answered without reading every row.
- **Two dimensions.** `groupBy2` is a second `dimension` column (400 when there is no `groupBy`, or it is the same column or not a dimension). The answer then also has `cells`, one per pair of values (`value` of `groupBy`, `value2` of `groupBy2`, either null for the subjects without one), each with `subjects` and the same per-column stats. It is how "average grade by study time and by mother's education" is answered in one call.
- **Cohort.** `top` (1-100) with `groupBy` and a numeric `sort` column answers "who are the best": `cohort` has `subjects` (the first `top` subjects with a number in the sort column; highest first, or lowest first with `desc` false) and `groups`, how many of them have each value of the `groupBy` dimension (`value` null: none). Compare it with `groups` (all subjects): "7 of the top 10 have a mother with higher education, against 27% of everyone".
- **Cohort (`where`).** Up to 12 conditions, each on a column of the request (`column`) with `values` (text, case ignored; at most 200) and/or `min` and `max` (a number, both included; a dimension whose values are numbers, such as age, works too). Only the subjects that pass every condition are kept, and a subject with no value in the column does not pass. Items, `total`, `matched`, `workflows`, `groups`, `overall`, `cells` and `cohort` all cover only those subjects. A column may be in the request only to filter by it. This is how a filter on one workflow (students of one school aged 10-12) narrows the others (their grades and incidents) through the subject.
- **Subject filter.** `subject` keeps only the subjects whose id contains the text, case ignored: `items` and `total` shrink to them, while `groups` and `overall` still cover every subject.

Response:

```json
{"subjectField":"student_id","columns":[{"name":"grade","workflow":"school-grades","kind":"mean","field":"grade"}],
 "items":[{"subject":"S1","values":{"grade":12.0,"incidents":null,"sex":"F"}}],
 "page":1,"pageSize":100,"total":412,"matched":380,
 "workflows":[{"workflow":"school-grades","subjects":400,"missing":12}]}
```

- **Rows.** Every subject that has rows in any column's workflow (a full outer join), so `total` is the number of subjects. A value is null when the subject has no rows in that workflow, or none with a number for the measure. A subject with no rows has null, not 0.
- **Totals.** `workflows` lists, per workflow, the subjects it has and how many of the join's subjects it lacks. `matched` is the subjects in every workflow of the request.
- **Where values come from.** Mean, sum, min, max and count come from `run_measures`, where the subject field is stored as a dimension. A dimension value comes from the workflow's rows, because measures group by one dimension at a time and cannot tell which student is female: it is the value the subject has most often (the smallest when tied). The segments of the workflow are decoded on every request.
- **Limit.** The join is built in memory: a column with more than 200,000 subjects answers 400 ("narrow the day range").

## Deletion

- **Runs.** `run_measures` rows belong to a run, so deleting the run deletes them.
- **Snapshots.**
  - A snapshot commit deletes the measures of the older runs ([datasets.md](datasets.md)).
  - An abort deletes the run's own measures.
  - The cleanup job also deletes measures that reached an aborted or superseded run late.
- **Retention.** `Retention:SummariesDays` deletes them by `received_at` ([retention.md](retention.md)).
