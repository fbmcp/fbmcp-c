# Categories

A category counts how many rows of a run matched a value of one workflow-defined category, for example a stacktrace signature. Unlike summaries, a category is not a group of standard columns: fbmcp-w decides the value while it reads the rows, then reports the count. Code: `src/Fbmcp.Api.Core/Runs/RunStore.cs` (writing), `src/Fbmcp.Api.Core/Ingest/IngestService.cs` (the ingest call) and `src/Fbmcp.Api.Core/Search/CategoryQueries.cs` (reading).

## What a category is

A workflow's `categories` section lists one entry per category:

```jsonc
"categories": [
  { "name": "exception", "attr": "stacktrace", "regex": "^(?<v>[^\\n]+)", "fallback": "(none)", "maxLength": 128 }
]
```

fbmcp-w derives a value for every row it counts (a regex capture, the attribute as it is, or the `fallback`), caps it to `maxLength`, and counts how many rows got each value on each UTC day. A category keeps every distinct value: there is no cap and no `other` bucket, in fbmcp-w or here. The portal shows the result per day and per value.

The same value is also written to the row as an attribute, so the rows behind a category can be listed with `GET /api/v1/rows?attrs={"exception":"..."}` ([row-queries.md](row-queries.md)).

## Two ways in, one row

- **From `run.result`** (remote work): each `categories` entry `{name, value, day, matched, firstTs, lastTs}` ([runs.md](runs.md)).
- **From fbmcp-w's own reporter** (every run, also cycles): `POST /ingest/categories` ([ingest.md](ingest.md)).

Both write `run_categories` keyed by (`run_id`, `name`, `value`, `day`), so the same value on the same day from both ways updates one row (`RunStore.cs:70`). `source` says which way came last.

Example reporter row and what it becomes:

```json
{"instance":"lab-01","cycle_id":"C00042","backup_dir":"/backup","workflow":"atm-errors","workflow_revision":3,
 "config_hash":"9f2c...","run_id":"01JDX...","name":"exception","value":"System.TimeoutException",
 "day":"2026-11-30","matched":17,"first_ts":"2026-11-30T08:01:12Z","last_ts":"2026-11-30T09:58:40Z"}
```

`matched` = 17, `value` is capped at 512 characters at the door (the agent caps first). A row with `matched` 0 means "checked, nothing matched".

A row needs a `name` and a non-empty `value`; otherwise the whole request is refused with 400. A `day` that is not `yyyy-MM-dd` is stored as no day (`""`).

## Reading (role `viewer`)

- `GET /api/v1/categories`: every category value over a range, most matches first, one page at a time (`page`, `pageSize` up to 500; the answer has `items`, `page`, `pageSize` and `total`). Filters: `runId`, `workflow` (one id, or several separated by commas: any of them), `name`, `from`, `to`, `search` (values that contain the text, case ignored) and `value` (repeat it for several).
- `GET /api/v1/categories/totals?by=day`: `matched` added up per value, per day, or both. The values drawn are the ones named with `value` (at most 20), or else the top `maxSeries` (1-20, default 8). Values left out are not added up anywhere: every row has a real `name` and `value` (`CategoryQueries.TotalsAsync`).

Time rules are the same as for summaries ([summaries.md](summaries.md)):

- `from` and `to` are event time. A category row matches when its events (`first_ts` to `last_ts`) overlap the range. One without event times uses the time it was received.
- The day of a total is the category row's own `day` value. Rows without a valid `day` have no day.

## Retention

`Retention:SummariesDays` also deletes `run_categories` by `received_at` ([retention.md](retention.md)).
