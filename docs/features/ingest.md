# Ingest of rows, summaries, categories and rules

The agent contract carries no rows. Matched rows, summary rows, category counts, rule rows and rule summaries reach fbmcp-c through the ingest API, with the agent's own token. Code: `src/Fbmcp.Api/Ingest/IngestEndpoints.cs` and `src/Fbmcp.Api.Core/Ingest/IngestService.cs`.

| Call | Body | Sent by |
|---|---|---|
| `POST /ingest/segments` | Binary segments ([../segment-format.md](../segment-format.md)) | fbmcp-w's own segment sender |
| `POST /ingest/rows` | `{"request": n, "rows": [ ... ]}` | fbmdr's `http` reporter, or any client |
| `POST /ingest/summaries` | `{"request": n, "rows": [ ... ]}` | fbmdr's `http` reporter |
| `POST /ingest/categories` | `{"request": n, "rows": [ ... ]}` | fbmcp-w's own category reporter |
| `POST /ingest/measures` | `{"request": n, "rows": [ ... ]}` | fbmcp-w, for a dataset's measures; groups sent again add up ([measures.md](measures.md)) |
| `POST /ingest/rules` | `{"request": n, "rows": [ ... ]}` | fbmdr's `http` reporter, as a rule `summaryReporters` entry |
| `POST /ingest/runs` | `{"run_id", "instance", "workflow", "status", "started_at", "finished_at", "error", "stats"}` | fbmcp-w, at the end of every cycle or local run ([runs.md](runs.md#ending-a-cycle-or-local-run-post-ingestruns)) |
| `POST /ingest/snapshots` | `{"run_id", "instance", "workflow", "outcome": "commit"\|"abort", "rows"}` | fbmcp-w, at the end of a snapshot workflow's run ([datasets.md](datasets.md#snapshots)) |

Every call answers 204 when stored or already stored, 400 when malformed, and 403 when a row belongs to another agent or the run belongs to another agent. Bodies may be gzip-compressed (`Content-Encoding`); the limit is 32 MB.

## Configuring a workflow

A workflow gets one `http` reporter per kind, pointing at fbmcp-c:

```jsonc
"report":  { "reporters": [ { "type": "http", "url": "https://localhost:5443/ingest/rows",
    "body": { "mode": "batch", "format": "template", "template": "{\"request\":{{request_index}},\"rows\":{{rows}}}" } } ] },
"summary": { "reporters": [ { "type": "http", "url": "https://localhost:5443/ingest/summaries",
    "body": { "mode": "batch", "format": "template", "template": "{\"request\":{{request_index}},\"rows\":{{rows}}}" } } ] }
```

The agent adds its own token to reporters whose URL is on its `remote.baseUrl`. Configs never name the token: fbmcp-w's workflow policy refuses `${env:FBMCP_API_TOKEN}` in a workflow.

A workflow that counts categories also lists them in a `categories` section; fbmcp-w derives the values and posts the counts to `/ingest/categories` itself ([categories.md](categories.md)):

```jsonc
"categories": [ { "name": "exception", "attr": "stacktrace", "regex": "^(?<v>[^\\n]+)", "maxLength": 128 } ]
```

fbmcp-w recognizes the `/ingest/rows` reporter and sends those rows as segments to `/ingest/segments` instead, unless `FBMCP_SEGMENTS=0` (`fbmcp-w/src/Fbmcp.Pipeline/Segments/SegmentRoute.cs`). The summary reporter stays on fbmdr. The config envelope warns when either reporter is missing ([configs.md](configs.md)).

## Rules

1. **One run per request.** Every row carries the same `run_id` (a ULID), and every `instance` is the token's agent.
2. **Unknown run.** When `runs` has no row for the `run_id`, ingest creates it ([runs.md](runs.md)). When the run belongs to another agent, or its workflow is not one the agent registered: 403.
3. **Stored once.** `ingest_requests` records (`run_id`, `kind`, `request`) with `ON CONFLICT DO NOTHING`, in the same transaction as the rows. A repeated request (an fbmdr or fbmcp-w retry sends the same `request` number) answers 204 and changes nothing.
4. **Detail rows.** The standard columns (`instance`, `cycle_id`, `backup_dir`, `workflow`, `workflow_revision`, `config_hash`, `run_id`, `terminal`, `archive`, `file`, `line`, `raw`, `event_ts`, `event_date`, `event_time`, `inner_archive`) are known. Every other column is an attribute. `raw` and `line` are required.
5. **JSON rows become segments.** Consecutive rows of one source, up to 1,000 and one UTC day, make one segment (`IngestService.cs:123`).
6. **Summary rows.** The run columns, `matched`, `first_ts` and `last_ts` are known; every other column is a group column ([summaries.md](summaries.md)).
7. **Category rows.** The run columns plus `name`, `value`, `day`, `matched`, `first_ts` and `last_ts` are known. A row needs a `name` and a non-empty `value`; `value` is capped at 512 characters ([categories.md](categories.md)).
8. **Rule segments.** A segment request whose header names a `rule` holds that rule's rows. Its request numbers are counted apart from the match segments' (`kind` `rule_segments`), and its rows do not add to the run's row count ([rules.md](rules.md)).
9. **Rule summary rows.** The run columns plus `rule`, `outcome`, `terminal`, `day`, `count`, `dur_count`, `dur_sum_ms`, `dur_min_ms`, `dur_max_ms`, `dur_sketch` (JSON text), `first_ts` and `last_ts`. One invalid row (unknown rule name or outcome, a sketch that does not add up to `dur_count`) refuses the whole request (400). A row replaces the stored row of the same run, rule, outcome, terminal and day ([rules.md](rules.md)).

## Storing segments

`StoreAsync` (`IngestService.cs:83`):

1. Ensure the run exists and is this agent's (one insert-if-missing, outside the main transaction).
2. Look up the source keys of the segments (cached; new sources are inserted).
3. Make sure the day partitions exist (cached; a missing day creates its whole month).
4. Take segment ids from the sequence.
5. Wait for a writer slot (`Ingest:Writers`, default 4).
6. In one transaction: claim the request number, `COPY` the segments and their rollups, add the row count to the run.
7. Bump the store's version, which changes the ETag of chart answers.

See [../performance/ingest-path.md](../performance/ingest-path.md) for why it is built this way.
