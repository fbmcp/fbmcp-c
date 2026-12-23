# Ingest

Matched rows, summaries, categories, measures and rules reach fbmcp-c through the ingest API, with the agent's own token. The agent contract carries no rows.

| Call | Body | Sent by |
|---|---|---|
| `POST /ingest/segments` | Binary segments ([segment-format.md](../segment-format.md)) | The agent's segment sender |
| `POST /ingest/rows` | `{"request": n, "rows": [ ... ]}` | An `http` reporter, or any client |
| `POST /ingest/summaries` | `{"request": n, "rows": [ ... ]}` | An `http` reporter |
| `POST /ingest/categories` | `{"request": n, "rows": [ ... ]}` | The agent's category reporter |
| `POST /ingest/measures` | `{"request": n, "rows": [ ... ]}` | The agent, for dataset measures ([measures.md](measures.md)) |
| `POST /ingest/rules` | `{"request": n, "rows": [ ... ]}` | An `http` reporter |
| `POST /ingest/runs` | Run outcome and stats | The agent, at the end of every cycle or local run ([runs.md](runs.md)) |

Every call answers 204 when stored or already stored, 400 when malformed, and 403 when a row or run belongs to another agent.

For a `dedupe` workflow, fbmcp-c stores the rows and ignores the agent's summaries, categories, measures and rule summaries: it computes them from the rows it keeps once the run has ended ([datasets.md](datasets.md#rows-read-again-dedupe)). Bodies may be gzip-compressed; the limit is 32 MB.

## Configuring a workflow

A workflow gets one `http` reporter per kind, pointing at fbmcp-c:

```jsonc
"report":  { "reporters": [ { "type": "http", "url": "https://localhost:5443/ingest/rows",
    "body": { "mode": "batch", "format": "template", "template": "{\"request\":{{request_index}},\"rows\":{{rows}}}" } } ] },
"summary": { "reporters": [ { "type": "http", "url": "https://localhost:5443/ingest/summaries",
    "body": { "mode": "batch", "format": "template", "template": "{\"request\":{{request_index}},\"rows\":{{rows}}}" } } ] }
```

The agent adds its own token to reporters on its `remote.baseUrl`; configs never name the token. A workflow that counts categories also lists them in a `categories` section, and the agent posts the counts to `/ingest/categories` ([categories.md](categories.md)).

The agent recognizes the `/ingest/rows` reporter and sends those rows as segments to `/ingest/segments` instead, unless `FBMCP_SEGMENTS=0`. The summary reporter stays on the JSON path. The config envelope warns when either reporter is missing ([configs.md](configs.md)).

## Rules

1. **One run per request.** Every row carries the same `run_id` (a ULID), and every `instance` is the token's agent.
2. **Unknown run.** Ingest creates it ([runs.md](runs.md)). Another agent's run, or an unregistered workflow: 403.
3. **Stored once.** `ingest_requests` records (`run_id`, `kind`, `request`) with `ON CONFLICT DO NOTHING`, in the same transaction as the rows. A repeated request answers 204 and changes nothing.
4. **Detail rows.** The standard columns are known; every other column is an attribute. `raw` and `line` are required.
5. **JSON rows become segments.** Consecutive rows of one source, up to 1,000 and one UTC day, make one segment.
6. **Summary rows.** The run columns, `matched`, `first_ts` and `last_ts` are known; every other column is a group column ([summaries.md](summaries.md)).
7. **Category rows.** A row needs a `name` and a non-empty `value`, capped at 512 characters ([categories.md](categories.md)).
8. **Rule segments.** A segment request whose header names a `rule` holds that rule's rows. Its request numbers are counted apart and its rows do not add to the run's row count ([rules.md](rules.md)).
9. **Rule summary rows.** One invalid row refuses the whole request; a row replaces the stored row of the same run, rule, outcome, terminal and day.

## Storing segments

1. Ensure the run exists and is this agent's.
2. Look up the source keys (cached; new sources are inserted).
3. Ensure the day partitions exist (cached; a missing day creates its whole month).
4. Take segment ids from the sequence.
5. Wait for a writer slot (`Ingest:Writers`, default 4).
6. In one transaction: claim the request number, `COPY` the segments and their rollups, add the row count to the run.
7. Bump the store's version, which changes the ETag of chart answers.

See [../performance/ingest-path.md](../performance/ingest-path.md).
