# Datasets: shape, field roles and personal fields

A workflow config may carry a `dataset` section (needs `schemaVersion` 4). It tells readers what the rows are. fbmcp-c stores it with the config, returns it on every workflow, and uses it to mask fields with the `personal` role.

## The section

| Key | Meaning |
|---|---|
| `shape` | `events` (default), `records` (one row per thing, no time axis) or `measurements` (values read at a time) |
| `mode` | `append` (default: every run adds its rows) or `snapshot` (every successful run is the whole dataset) |
| `key` | The attribute that names one thing; its role must be `id` |
| `fields` | Attribute name to role: `id`, `dimension`, `measure`, `time`, `text` or `personal` |
| `source.label` | What the portal calls a source instead of "Terminal", 1-32 characters |

The agent checks the section; fbmcp-c only checks that it is an object.

## The domain

Every workflow belongs to one domain (daph calls it the dashboard preset): `monitoring`, `schools`, `hotels`,
`financial` or `real-estate`. `GET /api/v1/workflows` returns it as `preset` on each workflow, and `?preset=hotels`
lists only that domain's workflows (an unknown preset is 400). fbmcp-query uses it to serve one domain at a time.

- **Named.** `dataset.dashboard.preset` in the config decides, when it is one of the five.
- **Guessed.** Otherwise the fields decide (`Presets.Of` in `Fbmcp.Api.Core/Configs/Presets.cs`), with the same rules
  as daph's `inferPreset`: open/high/low/close is financial; a price with a postcode, property type or tenure (or an id
  like `ppd` or `real-estate`) is real-estate; hotel figures (`revpar`, `gop`, `booking_id`, ...) or an id with `hotel`
  or `pnl` is hotels; a subject, `records` or `measurements` is schools; everything else is monitoring.
- **Plain events** (no `dataset` section) are monitoring.

## Snapshots

With `mode: snapshot`, the newest successful run is the workflow's data. The agent ends every run of a snapshot workflow with `POST /ingest/snapshots`. The token must be the run's own agent, and the latest config must say `mode: snapshot`; otherwise 403 or 400.

| `outcome` | What fbmcp-c does |
|---|---|
| `commit` | Checks that the run stored `rows` match rows; 409 if not. Then deletes the data of every older run and marks them `superseded`; this run becomes `committed`. A repeat changes nothing. |
| `abort` | Deletes this run's data and marks it `aborted`. The last committed snapshot stays. A committed run cannot be aborted (400). |

- **The data of a run** is its rows, rollups, summaries, categories, measures and rule data. The run record, its events and its ingest records stay, so the Runs page keeps the history.
- **Older and newer** go by run id: ULIDs sort by when the run started. An older run that commits after a newer one is marked `superseded`. Newer runs still in progress are never touched.
- **One change at a time.** Commits and aborts of one workflow take an advisory lock.
- **While a run is in progress**, its rows show next to the last snapshot, until it commits or aborts.
- **A run that never ends** has its data deleted by maintenance as `aborted`, once it is older than `Retention:SnapshotStaleHours` (24; 0 never) and the workflow has a committed snapshot ([retention.md](retention.md)).
- **Readers need nothing special.** `GET /api/v1/workflows` gives each snapshot workflow's `snapshot`: the committed `runId`, when (`at`) and its `rows`.

A snapshot replaces the whole workflow, not one source. History is not kept, except a digest of the replaced export:

- **The digest.** At a commit, before older data is deleted, fbmcp-c keeps per dimension value and measure its rows and their sum, over every day, plus the row count. The earlier digest is replaced.
- **What it is for.** `GET /api/v1/measures/changes` compares the current export with it ([measures.md](measures.md)).
- **Retention.** Digests follow `Retention:SummariesDays`.

## Masking personal fields

Users who are not admins never see the value of a `personal` field:

- Row answers set each personal attribute to `•••`; the row's `masked` list names the fields.
- In the raw line, each personal value is replaced by `•••`, found as written and in its CSV-quoted form, longest first.
- If any personal value is shorter than 3 characters, the whole raw line becomes `•••` and `masked` also holds `raw`.
- `GET /api/v1/rows/attrs` leaves personal fields out for everyone, because its answer is cached.

Admins see every value.

## Probing

A filter could reveal a personal value by guessing it. So for users who are not admins:

- An `attrs` filter on a personal field returns 400.
- A series on a personal `attr` returns 400.

Categories, summaries and rules cannot count a personal field; the agent rejects such configs.

## Limits

- `text` search reads the raw line before masking, so a value can still be guessed by searching for it.
- Values written into the raw line in another form are not found, and stay visible.
- The AI tools call fbmcp-c with the user's own token, so the same masking applies.
