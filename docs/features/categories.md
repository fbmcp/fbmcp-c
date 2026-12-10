# Categories

A category counts how many rows of a run matched a value of one workflow-defined category, for example a stacktrace signature. The agent derives the value while it reads the rows, then reports the count.

## What a category is

A workflow's `categories` section lists one entry per category:

```jsonc
"categories": [
  { "name": "exception", "attr": "stacktrace", "regex": "^(?<v>[^\\n]+)", "fallback": "(none)", "maxLength": 128 }
]
```

The agent derives a value for every row it counts (a regex capture, the attribute as it is, or the `fallback`), caps it to `maxLength`, and counts how many rows got each value on each UTC day. A category keeps every distinct value: there is no cap and no `other` bucket.

The same value is also written to the row as an attribute, so the rows behind a category can be listed with `GET /api/v1/rows?attrs={"exception":"..."}` ([row-queries.md](row-queries.md)).

## Two ways in, one row

- **From `run.result`** (remote work): each `categories` entry `{name, value, day, matched, firstTs, lastTs}` ([runs.md](runs.md)).
- **From the agent's reporter** (every run, also cycles): `POST /ingest/categories` ([ingest.md](ingest.md)).

Both write `run_categories` keyed by (`run_id`, `name`, `value`, `day`), so the same value on the same day from both ways updates one row. `source` says which way came last.

`matched` is the count; `value` is capped at 512 characters at the door. A row with `matched` 0 means "checked, nothing matched".

A row needs a `name` and a non-empty `value`; otherwise the whole request is refused with 400. A `day` that is not `yyyy-MM-dd` is stored as no day (`""`).

## Reading (role `viewer`)

- `GET /api/v1/categories`: every category value over a range, most matches first, paged. Filters: `runId`, `workflow` (one id or several separated by commas), `name`, `from`, `to`, `search` and `value`.
- `GET /api/v1/categories/totals?by=day`: `matched` added up per value, per day, or both. The values drawn are the ones named with `value` (at most 20), or else the top `maxSeries` (1-20, default 8).

Time rules are the same as for summaries ([summaries.md](summaries.md)):

- `from` and `to` are event time. A category row matches when its events (`first_ts` to `last_ts`) overlap the range. One without event times uses the time it was received.
- The day of a total is the category row's own `day` value.

## Retention

`Retention:SummariesDays` also covers `run_categories` ([retention.md](retention.md)).
