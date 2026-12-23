# Runs and run events

A run is one execution of a workflow on an agent, named by a ULID the agent picks. fbmcp-c learns about it in one of two ways:

- **Remote work.** The agent posts events for a work item it claimed; the run's `origin` is `work`.
- **Rows first.** Ingest receives rows of a run it does not know and creates it with origin `cycle` (when `cycle_id` is set) or `local`, status `running`. These runs send no `run.result`, so the agent ends them with `POST /ingest/runs`.

## Ending a cycle or local run (`POST /ingest/runs`)

The agent calls this once at the end of every cycle and local run:

```json
{"run_id":"<ulid>","instance":"<agent id>","workflow":"<id>","status":"succeeded|failed|cancelled",
 "started_at":"<ISO UTC>","finished_at":"<ISO UTC>","error":"<optional text>",
 "stats":{"files":0,"filesFailed":0,"records":0,"bytes":0,"rows":0,"rejected":0,"durationMs":0,"rowsPerSec":0}}
```

- The run is created when its rows have not arrived yet.
- It sets `status`, `first_event_at`, `last_event_at`, `finished_at` and `runs.result = {status, stats, error}`, plus `source` for a source run ([sources.md](sources.md)).
- Sending it again stores the same values. A run with `origin = work` is never changed and answers 204.
- 204 stored or already stored, 400 malformed, 403 when the run belongs to another agent or the workflow is not registered.

## Runs that are going on

A run is active when it has no `finished_at` and sent something in the last 10 minutes (rows or events; a run that sent nothing yet counts from when it was created). A run whose agent stopped never finishes, so it drops out after that time. The portal asks for active runs to list them in the queue and to show that ingestion is running. A cycle or local run exists only once its first rows arrive.

## Events (`POST /runs/{runId}/events`)

In one transaction:

1. The work item must exist (404) and be claimed by this agent (403).
2. Insert the run if missing, then lock it. A run first created by ingest becomes `origin = work` with its `work_id`.
3. Link the work item to the run at the first event.
4. Insert all events with `ON CONFLICT (run_id, seq) DO NOTHING`; re-sent events are ignored.
5. A `run.result` event stores its data in `runs.result`, sets the run's status and finished time, finishes the work item (the first result wins), and writes its `summary`, `categories` and `rules.summary` entries to their tables.

A late result from an agent that lost its lease is still stored.

### What the portal reads

The agent sends, in `run.result`, a `stats` object: `files`, `filesFailed`, `records`, `bytes`, `rows`, `rejected`, `durationMs`, `rowsPerSec`, `cpuAvgPct`, `cpuPeakPct` and `ramPeakBytes`; and every few seconds a `run.resources` event `{ "cpuPct": 41.5, "ramBytes": 512000000 }`. Any event type of at most 64 characters is stored. CPU and memory belong to the agent process, so runs that overlap share them.

## Operator calls (role `viewer`)

- `GET /api/v1/runs`: paged, filtered by workflow, agent, origin, cycle or work id, newest first. `active=true` keeps only the runs that are going on now.
- `GET /api/v1/runs/{runId}`: the run with its `result`.
- `GET /api/v1/runs/{runId}/events?afterSeq=&limit=`: events in seq order (limit 1 to 5000).
- `GET /api/v1/stream/runs/{runId}`: the same events live ([live-updates.md](live-updates.md)).

Events are deleted after `Retention:RunEventsDays` (90); runs and their results stay ([retention.md](retention.md)).
