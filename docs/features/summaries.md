# Summaries

A summary row says how many rows a run matched per group, for example per terminal and day. Summaries are small, so the portal's overview charts read them instead of rows. Code: `src/Fbmcp.Api.Core/Runs/RunStore.cs` (writing) and `src/Fbmcp.Api.Core/Search/SummaryQueries.cs` (reading).

## Two ways in, one row

- **From `run.result`** (remote work): each `summary` entry `{group, matched, firstTs, lastTs}` ([runs.md](runs.md)).
- **From fbmdr's `http` reporter** (every run, also cycles): `POST /ingest/summaries` ([ingest.md](ingest.md)).

Both write `run_summaries` keyed by (`run_id`, `group_key`). `group_key` is the SHA-256 of the canonical JSON of the group values, so the same group from both ways updates one row (`RunStore.cs:55`). `source` says which way came last.

Example reporter row and what it becomes:

```json
{"instance":"lab-01","cycle_id":"C00042","backup_dir":"/backup","workflow":"atm-errors","workflow_revision":3,
 "config_hash":"9f2c...","run_id":"01JDX...","terminal":"T42","day":"2026-11-30",
 "matched":17,"first_ts":"2026-11-30T08:01:12Z","last_ts":"2026-11-30T09:58:40Z"}
```

`group_values` = `{"day":"2026-11-30","terminal":"T42"}`, `terminal` = `T42` (copied out for fast filters), `matched` = 17.

A row with `matched` 0 means "checked, nothing found".

## Reading (role `viewer`)

- `GET /api/v1/summaries`: paged rows, filtered by run, workflow, terminal, config hash and time. `workflow` is one
  id, or several separated by commas (any of them), here and in `totals`, like the row and category endpoints
  (`SummaryFilter.WorkflowIds`).
- `GET /api/v1/summaries/totals?by=terminal,day`: `matched` added up per workflow, terminal, day, or any mix (`by=workflow,day` gives every workflow in one request), grouped in the database (`SummaryQueries.cs:48`).

Time rules:

- `from` and `to` are event time. A summary matches when its events (`first_ts` to `last_ts`) overlap the range. One without event times uses the time it was received.
- The day of a total is the summary's own `day` group value (in fbmcp-w's default `groupBy`). Summaries without a valid `day` have no day.
