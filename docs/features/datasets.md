# Datasets: shape, field roles and personal fields

A workflow config may carry a `dataset` section. It tells readers what the rows are. fbmcp-c stores it with the config, returns it on every workflow, and uses it to mask fields with the `personal` role.

## The section

| Key | Meaning |
|---|---|
| `shape` | `events` (default), `records` (one row per thing, no time axis) or `measurements` (values read at a time) |
| `dedupe` | `true`: a row read again is stored once |
| `key` | The field, or list of fields, that names one thing; `@source` is the terminal, `@time` the row's time |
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

## Rows read again: `dedupe`

Exports often repeat rows: a daily bookings file lists every open booking again. With `dedupe: true` fbmcp-c stores each row once, and with `key` it keeps the newest version of each thing and the older ones as history.

```mermaid
flowchart LR
  A[Agent sends rows] --> S[(row_segments)]
  R[Run ends] --> E{Failed or cancelled?}
  E -- yes --> X[Dropped: its data is deleted]
  E -- no --> P[Pending]
  P --> J[Dedupe job]
  J --> S
  J --> H[(row_history: replaced versions)]
  J --> K[(row_keys: key to day)]
  J --> T[Totals rebuilt from the kept rows]
  T --> D[Done]
```

### When a run ends

- **Failed or cancelled** (from `/ingest/runs` or a work result): the run is `dropped` and its data deleted. Rows that arrive for it later are deleted too.
- **Any other status**: the run is `pending`. The dedupe job (`Dedupe:IntervalSeconds`, 5) handles pending runs one workflow at a time, under an advisory lock, oldest run first, and marks them `done`. Runs are handled in batches of at most `Dedupe:MaxRows` rows (200,000), because their rows and the stored rows of their days are in memory. A run is never split: the largest run sets the memory fbmcp-c needs.
- **Totals** of a run whose rows changed are counted again one run at a time and written day by day. A run may cover years, with a total per day, dimension value and measure, so all of them together would not fit in memory.
- **Late rows** for a pending or done run reopen it to `pending`, so they are deduped too.

### Which rows are kept

- **The same row.** Two rows are the same when their terminal, time and stored attributes are equal. Line, file, archive, raw text, and values taken from file, archive, path or sheet names are not compared.
- **Without `key`**, a repeat of a stored row is dropped.
- **With `key`**, the rows one run read for a key are one version: every night of a booking, every line of an order. A version with the same rows as the key's current one is dropped. Any other replaces it as a whole, and the old rows move to `row_history`, with the run that replaced them and when. The same row twice in one read is stored once.
- **Order.** Rows are compared by run id (ULIDs sort by start time), then by segment.
- **Rules.** Each case is keyed by its rule and its first line. A case read again is dropped. A case that finished since replaces its open version. File and line columns are not compared.

### Totals

For these workflows fbmcp-c ignores the totals the agent sends. The job rewrites the affected days of each run and rebuilds from the kept rows: rollups, summaries (groups `attrs.X` included), categories, measures, rule summaries and minute stats, subject dimensions, and the run's `rowCount`.

### Readers

- `GET /api/v1/workflows` gives each dedupe workflow's `dedupe`: the last done run (`runId`), when (`at`), and the rows stored now.
- A run's `dedupe` is `pending`, `done` or `dropped`.
- `GET /api/v1/measures/changes` compares totals before and after the last read; `GET /api/v1/measures/asof` reads them as they stood at an earlier time ([measures.md](measures.md)).
- Retention deletes `row_history` and `row_keys` with the days and runs they belong to ([retention.md](retention.md)).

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
