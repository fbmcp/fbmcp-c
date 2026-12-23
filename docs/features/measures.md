# Measures

The agent adds up a dataset's `measure` and `dimension` fields while it reads the rows. fbmcp-c stores them in `run_measures` and serves them to the portal and to fbmcp-query.

## Ingest

`POST /ingest/measures` takes `{"request": n, "rows": [...]}` with the agent's token.

- **Rows.** Each row names a run, a UTC `day` (`""` without a time), a `dimension` (`""` for every row, `@source` for the terminal), a `value`, a `measure` (`""` for the row count), and `n`. A measure row also has `invalid`, `sum`, `min`, `max` and a `sketch`.
- **Validation.** A row is refused (400) when a name is longer than 128 characters, a count is negative, a value has no dimension, or the sketch does not hold exactly `n` values. Values longer than 512 characters are cut.
- **Merging.** A group already stored is added to: counts and sums add up, min and max widen, sketches merge. Requests of one run are serialized by the run's row lock.
- **Retries.** A request number is stored once. A retried request answers 204 and changes nothing.

## The sketch

`MeasureSketch` matches the agent's `ValueSketch`; both test suites assert the same JSON.

- **Exact form.** Every distinct value with its count, up to 64 values: `{"v":[…],"n":[…]}`.
- **Bucket form.** Past that, signed 1% log buckets: `{"b","n","nb","nn","z"}`.
- **Quantiles.** The value of rank `ceil(q × count)`: exact in the exact form, within 1% in the bucket form.

## Reading

All endpoints need the viewer role. They take one `workflow`, a `dimension` and a `measure`. `from` and `to` are UTC days, `to` exclusive; with either, rows without a time are left out. A dimension or measure that the dataset marks personal is refused with 400.

### `GET /api/v1/measures`

One row per dimension value with `n`, `invalid`, `sum`, `mean`, `min`, `max`, `p10`, `p50`, `p90` and `runs`, paged.

- Every value is listed, with no cap and no "other"; grouping, sorting and paging happen in Postgres.
- Quantiles are read only for the values on the page, from their merged sketches.
- `sort` is `n` (default), `sum`, `mean`, `min`, `max` or `value`; `desc` is true by default, except for `value`. `search` keeps values that contain the text, case ignored.
- With `measure` empty, `n` is the number of rows and `mean` is null.

### `GET /api/v1/measures/distribution`

The spread of one `value`: its totals, `p10` to `p90`, `exact`, and `points` (value and count). A value with no rows answers 404. `measure` is required.

### `GET /api/v1/measures/changes`

What the last read of a `dedupe` workflow changed ([datasets.md](datasets.md#rows-read-again-dedupe)). It takes one `workflow`, `minRows` (default 10) and `limit` (1-100, default 20).

- **`previous` and `current`.** The read before the last and the last one: each run, when it was deduped and the rows stored after it. `previous` is null until a second read is done.
- **After** is every row stored now. **Before** is the same without the rows the last read added, and with the versions it replaced (`row_history`) back.
- **`items`.** One per dimension value and measure, with `beforeN`, `beforeMean`, `afterN` and `afterMean`. A side is null when the value had no rows then.
- **What is listed.** A row count whose change is at least `minRows`; a measure's mean when both sides have at least `minRows` rows of it.
- **Order.** By `score`, the relative change, largest first, at most `limit`. Personal fields are left out.

### `GET /api/v1/measures/asof`

A `dedupe` workflow's measure per UTC day and dimension value as it stood at an earlier time: what the data said then, before later reads added or corrected rows. Hotels call it pace: the bookings held for each stay day 30 days before, against those held now.

| Parameter | Meaning |
|---|---|
| `workflow` | One `dedupe` workflow; any other answers 400. |
| `asOf` | The time to look back to. |
| `dimension` | A dimension field, `@source`, or empty for every row. |
| `measure` | A measure field, or empty to count rows. |
| `from`, `to` | The rows' UTC days, both included, at most 400 days apart. |

- **What counts.** A row version counts when its run was deduped and finished at or before `asOf`, and it was not replaced by then.
- **Answer.** `asOf` and `items`, each with `day`, `value`, `n`, `sum` and `mean` (null for the row count). Rows without a time have day `""`.
- **Not yet deduped.** A run still `pending` does not count until the dedupe job has handled it.
- **Personal fields** are refused with 400.

### `POST /api/v1/measures/join`

Workflows side by side by subject: one row per subject, one value per column. It is a POST only because the columns are a list; it reads and changes nothing.

```json
{"columns":[
   {"name":"grade","workflow":"school-grades","kind":"mean","field":"grade"},
   {"name":"incidents","workflow":"school-incidents","kind":"count"},
   {"name":"sex","workflow":"school-students","kind":"dimension","field":"sex"}],
 "from":"2025-09-01","to":"2026-07-01","sort":"grade","desc":true,"page":1,"pageSize":100}
```

- **Columns.** 1-8. `kind` is `mean`, `sum`, `min` or `max` of the measure in `field`, `count` (the subject's rows), or `dimension` (the value of the dimension in `field`). `name` is unique per request.
- **Subject.** Every workflow needs `dataset.subject.field`, and it must be the same field name in all of them (400 otherwise). Subjects are joined by their value, as text.
- **Sort and paging.** `sort` is `subject` (default) or a column name; subjects without a value sort last. `pageSize` is 1-500 (default 100).
- **Group by.** `groupBy` names a `dimension` column. The answer then has `groups`, one per value of that dimension, and `overall` for every subject, each with `subjects` and per numeric column `n`, `mean`, `median`, `min` and `max`.
- **Two dimensions.** `groupBy2` is a second `dimension` column; the answer also has `cells`, one per pair of values.
- **Cohort.** `top` (1-100) with `groupBy` and a numeric `sort` column answers "who are the best": `cohort` has the first `top` subjects and how many have each value of the `groupBy` dimension.
- **Cohort (`where`).** Up to 12 conditions on columns, with `values` and/or `min` and `max`. Only the subjects that pass every condition are kept, and every part of the answer covers only those subjects.
- **Subject filter.** `subject` keeps only the subjects whose id contains the text; `groups` and `overall` still cover every subject.
- **Personal fields** are refused with 400.
- **Limit.** A column with more than 200,000 subjects answers 400.

Every subject that has rows in any column's workflow is returned; `total` is the number of subjects. A value is null when the subject has no rows in that workflow, or none with a number. `workflows` lists, per workflow, the subjects it has and how many it lacks; `matched` is the subjects in every workflow of the request. Mean, sum, min, max and count come from `run_measures`; a dimension value is the value the subject has most often, from the workflow's rows.

## Deletion

`run_measures` rows belong to a run, so deleting the run deletes them. For a `dedupe` workflow the dedupe job rewrites them from the rows it keeps, and a failed or cancelled run loses its own. `Retention:SummariesDays` covers them ([retention.md](retention.md)).
