# Datasets: shape, field roles and personal fields

A workflow config may carry a `dataset` section (needs `schemaVersion` 4). It tells readers what the rows are. fbmcp-c stores it with the config and uses it in two ways:

- It returns it on every workflow in `GET /api/v1/workflows` as `dataset`, so the portal and the AI tools can pick a fitting view.
- It masks fields with the `personal` role in row answers.

Code: `src/Fbmcp.Api.Core/Configs/Datasets.cs`, `src/Fbmcp.Api/Operator/DataEndpoints.cs`.

## The section

| Key | Meaning |
|---|---|
| `shape` | `events` (default: things that happen at a time), `records` (one row per thing, no time axis) or `measurements` (values read at a time). |
| `mode` | `append` (default: every run adds its rows) or `snapshot` (every successful run is the whole dataset; see [Snapshots](#snapshots)). |
| `key` | The attribute that names one thing, for example `student_id`. Its role must be `id`. |
| `fields` | Attribute name to role: `id`, `dimension`, `measure`, `time`, `text` or `personal`. |
| `source.label` | What the portal calls a source instead of "Terminal", 1-32 characters. |

The agent checks the section (`fbmcp validate`). fbmcp-c only checks that it is an object; it reads the latest revision of each workflow.

## Snapshots

Some sources are exported whole every time, such as a school's workbook. With `mode: append`, importing the export twice would show every row twice. With `mode: snapshot`, the newest successful run is the workflow's data. Code: `src/Fbmcp.Api.Core/Runs/Snapshots.cs`.

fbmcp-w ends every run of a snapshot workflow with `POST /ingest/snapshots`. The agent token must be the run's own agent, and the workflow's latest config must say `mode: snapshot`; otherwise 403 or 400.

| `outcome` | What fbmcp-c does |
|---|---|
| `commit` (the run succeeded) | Checks that it stored `rows` match rows for the run; 409 if not. Then, in one transaction, deletes the data of every older run of the workflow and marks them `superseded`, and marks this run `committed`. A repeat changes nothing. |
| `abort` (the run failed, was cancelled, or read only part of its input) | Deletes this run's data and marks it `aborted`. The last committed snapshot stays. A committed run cannot be aborted (400). |

- **The data of a run** is its rows, its per-minute rollups, its summaries, its categories, its measures ([measures.md](measures.md)) and its rule data. The run record, its events and its ingest records stay, so the Runs page keeps the history (`runs.snapshot`, `runs.snapshot_at`).
- **Older and newer** go by run id: run ids are ULIDs, which sort by the time the run started on the agent. An older run that commits after a newer one is marked `superseded` at once. Newer runs still in progress are never touched.
- **One change at a time.** Commits and aborts of one workflow take a transaction-level advisory lock.
- **While a run is in progress**, its rows show next to the last snapshot, until it commits or aborts.
- **A run that never ends** (the agent stopped) has its data deleted by the maintenance job, as `aborted`, once it is older than `Retention:SnapshotStaleHours` (24; 0 never) and the workflow has a committed snapshot ([retention.md](retention.md)). The same pass deletes data that reached an `aborted` or `superseded` run after it ended (a request still in flight at the abort); until then those rows show.
- **No audit entry.** The replacement is recorded on the runs (`snapshot`, `snapshot_at`) and in the run's `snapshot.ended` event, not in the audit log.
- **Readers need nothing special.** Counts, charts, reports and the AI tools read what is left. `GET /api/v1/workflows` gives each snapshot workflow's `snapshot`: the committed `runId`, when it committed (`at`) and its `rows`. Each run in `GET /api/v1/runs` has its `snapshot` state.

A snapshot replaces the whole workflow, not one source: two workbooks sent to one snapshot workflow by separate runs replace each other. History is not kept, except a digest of the export that was replaced last:

- **The digest** (`snapshot_digests`, `Snapshots.KeepDigestAsync`). At a commit, before the older runs' data is deleted, fbmcp-c keeps what the last committed export held: per dimension value and measure, its rows (`n`) and their sum, over every day, plus its row count (dimension, value and measure all ""). No rows, no sketches and no days are kept, and the workflow's earlier digest is replaced. So it is no larger than one export's measures.
- **What it is for.** `GET /api/v1/measures/changes` compares the current export with it ([measures.md](measures.md)), so the portal can say "the average Math grade fell from 10.4 to 9.1 since the last export".
- **Retention.** Digests follow `Retention:SummariesDays`, by when the replaced export committed ([retention.md](retention.md)).

## Masking personal fields

Users who are not admins never see the value of a `personal` field:

- `GET /api/v1/rows` and `GET /api/v1/rows/{id}` set each personal attribute to `•••`. The row's `masked` list names the masked fields.
- The raw line has each personal value replaced by `•••`. A value is found as written and in its CSV-quoted form (quotes doubled), longest first.
- If any personal value is shorter than 3 characters, the whole raw line becomes `•••` and `masked` also holds `raw`. A short value would otherwise mask unrelated text.
- `GET /api/v1/rows/attrs` leaves personal fields out for everyone, because its answer is cached.

Admins see every value. That is a phase-1 decision.

## Probing

A filter could reveal a personal value by guessing it. So for users who are not admins:

- An `attrs` filter on a personal field returns 400.
- A series on a personal `attr` returns 400.

Categories, summaries and rules cannot count a personal field; the agent rejects such configs.

## Limits

- `text` search still reads the raw line before masking. A user can guess a personal value by searching for it and seeing whether rows match.
- Values written into the raw line in another form (JSON-escaped, reformatted) are not found, and stay visible in raw.
- The AI tools call fbmcp-c with the user's own token, so the same masking applies to them.
