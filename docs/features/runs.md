# Runs and run events

A run is one execution of a workflow on an agent, named by a ULID the agent picks. fbmcp-c learns about a run in one of two ways:

- **Remote work.** The agent posts events for a work item it claimed. The run's `origin` is `work`.
- **Rows first.** Ingest receives rows or summaries of a run it does not know. It creates the run with `origin` `cycle` (when `cycle_id` is set) or `local` (from `fbmcp run`), and status `unknown` (`src/Fbmcp.Api.Core/Ingest/IngestService.cs:269`). Cycle and local runs send no `run.result`, so fbmcp-w ends them with `POST /ingest/runs` (below); until that call arrives they stay `unknown`.

## Ending a cycle or local run (`POST /ingest/runs`)

fbmcp-w calls this once at the end of every cycle and `fbmcp run` run, with the agent token (`IngestService.IngestRunAsync`):

```json
{"run_id":"<ulid>","instance":"<agent id>","workflow":"<id>","status":"succeeded|failed|cancelled",
 "started_at":"<ISO UTC>","finished_at":"<ISO UTC>","error":"<optional text>",
 "stats":{"files":0,"filesFailed":0,"records":0,"bytes":0,"rows":0,"rejected":0,"durationMs":0,"rowsPerSec":0}}
```

- The run is created when its rows have not arrived yet (`cycle` with an optional `cycle_id`, else `local`), so the call may come before or after the rows.
- It sets `status`, `first_event_at = started_at`, `last_event_at` and `finished_at = finished_at`, and `runs.result = {status, stats, error}` (`error` only when sent), the shape of a work run's `run.result`.
- Sending it again stores the same values. A run with `origin = work` is never changed: it finishes through `run.result`, and the call answers 204.
- 204 stored or already stored, 400 for a malformed body (bad status or time, non-numeric stats), 403 when the run belongs to another agent or the workflow is not one the agent registered.

## Events (`POST /runs/{runId}/events`)

`RunService.PostEventsAsync` (`src/Fbmcp.Api.Core/Runs/RunService.cs:24`), in one transaction:

1. The work item must exist (else 404) and be claimed by this agent (else 403).
2. Insert the run if missing, then lock it (`RunStore.EnsureLockedAsync`). A run first created by ingest becomes `origin = work` with its `work_id`.
3. Link the work item to the run at the first event, so the portal can follow it live.
4. Insert all events in one statement with `unnest` and `ON CONFLICT (run_id, seq) DO NOTHING`. Re-sent events are ignored.
5. A `run.result` event:
   - stores its data in `runs.result` and sets `status`, `finished_at`, `revision`, `config_hash`, `cycle_id` from it;
   - finishes the work item, unless it is finished already (the first result wins);
   - writes each `summary` entry to `run_summaries` ([summaries.md](summaries.md)) each `categories` entry to `run_categories` ([categories.md](categories.md)), and each `rules.summary` entry to `run_rule_summaries` ([rules.md](rules.md)).

A late result from an agent that lost its lease is still stored with its run.

### What the portal reads from a run

fbmcp-c stores `run.result` and the events as they come; the portal's run page reads them for the run's statistics
([daph docs/features/runs.md](https://github.com/)). fbmcp-w sends, in `run.result`, a `stats` object:
`files`, `filesFailed`, `records`, `bytes` (size of the archives read), `rows`, `rejected`, `durationMs`, `rowsPerSec`,
`cpuAvgPct`, `cpuPeakPct` (share of all cores, 0-100) and `ramPeakBytes`; and every few seconds during the run a
`run.resources` event `{ "cpuPct": 41.5, "ramBytes": 512000000 }`. Any event type of at most 64 characters is stored, so
these need nothing special here. CPU and memory are the agent process's, so runs that overlap share them.

Example batch:

```json
{"agentId":"lab-01","workId":"01JDX...","events":[
  {"seq":1,"type":"run.started","time":"2026-11-30T10:00:00Z","data":{}},
  {"seq":9,"type":"run.result","time":"2026-11-30T10:00:42Z","data":{
     "status":"succeeded","revision":3,"configHash":"9f2c...",
     "summary":[{"group":{"terminal":"T42","day":"2026-11-30"},"matched":17,
                 "firstTs":"2026-11-30T08:01:12Z","lastTs":"2026-11-30T09:58:40Z"}],
      "categories":[{"name":"exception","value":"System.TimeoutException","day":"2026-11-30","matched":17,
                 "firstTs":"2026-11-30T08:01:12Z","lastTs":"2026-11-30T09:58:40Z"}]}}]}
```

## Operator calls (role `viewer`)

- `GET /api/v1/runs`: paged, filtered by workflow, agent, origin, cycle or work id, newest first.
- `GET /api/v1/runs/{runId}`: the run with its `result`.

The portal reads `status`, `firstEventAt` (Started), `finishedAt` (Took = `finishedAt - firstEventAt`) and `rowCount` from each run in the list, and `result.stats` (`rows`, `rowsPerSec`, `durationMs`, ...) and `result.error` from the run's detail, for every origin.
- `GET /api/v1/runs/{runId}/events?afterSeq=&limit=`: events in seq order (limit 1 to 5000).
- `GET /api/v1/stream/runs/{runId}`: the same events live ([live-updates.md](live-updates.md)).

Events are deleted after `Retention:RunEventsDays` (90); runs and their results stay ([retention.md](retention.md)).
