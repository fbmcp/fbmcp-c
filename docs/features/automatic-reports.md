# Automatic reports

fbmcp-c makes reports by itself: for each workspace, a daily, weekly or monthly one. Everything in them is calculated: the numbers, the charts and the sentences. When AI mode is on, an AI summary is added afterwards. Without it, or when it fails, the report is complete all the same.

An automatic report is a [report document](report-documents.md) with status `final`, which every signed-in user can read. daph shows it, copies it and exports it like any other.

```mermaid
flowchart LR
  job["AutoReportJob"] --> run["AutoReportRunner<br/>one round at a time"]
  run --> svc["AutoReportService<br/>schedules, due, keep"]
  svc --> build["ReportBuilder<br/>recipe → blocks"]
  build --> pg[("PostgreSQL<br/>report_documents")]
  run -- "facts, no data access" --> assist["fbmcp-assist<br/>AI summary"]
  assist --> pg
```

## Which workspaces

A workspace is the workflows with the same `dataset.dashboard.title`, as on the dashboards. A `dataset.dashboard` that names no known `preset` does not count, as in daph. It gets reports when its vertical has a recipe. **Monitoring** has one.

## Schedules

| Cadence | Covers | Compared with | Default |
|---|---|---|---|
| `daily` | one UTC day | the same weekday a week earlier | off |
| `weekly` | Monday to Sunday | the week before | on |
| `monthly` | a calendar month | the month before | off |

A schedule belongs to a vertical and a workspace title. A workspace with a new title starts with the defaults.

## When a report is made

The job looks every `AutoReports:IntervalSeconds`.

- A period's report is due when the period is over and newer data has arrived, or `AutoReports:GraceHours` after its end.
- Data that is all older (an archive of last year's logs) gives one report, for the period of its newest event.
- When data that was arriving stops, one report says "No new data". After it, nothing is made until data comes again.
- A due report waits while a run of the workspace still sends rows or its rows are being deduped, at most `AutoReports:MaxWaitHours`.
- Data that arrives later for days already reported sets `newerData` on the report. It is not made again by itself: an operator decides.
- The newest `AutoReports:Keep` reports of each schedule are kept.
- A report that an operator deleted does not come back by itself.

Each period has one report: a unique index holds that. Several fbmcp-c instances can share a database; an advisory lock lets one of them do a round at a time. A report is saved in one transaction, so a server that stops in the middle leaves nothing half made. Without valid fbmcp-c and daph licenses nothing is made.

## Calls

| Call | Role | Does |
|---|---|---|
| `GET /api/v1/report-schedules` | `viewer` | Every workspace's three schedules, with the time of its newest data |
| `PUT /api/v1/report-schedules` | `operator` | Sets `enabled` and `useAi` of one schedule. In the security log |
| `POST /api/v1/report-schedules/produce` | `operator` | Makes the report of the period that holds `day` now, in place of the one made before. Without `day`: the last period with data that is over |

`produce` answers 404 for an unknown workspace, 400 for a period that is not over, and 409 when the days have no data or the same report is being made.

## Recipes

A recipe (`src/Fbmcp.Api.Core/AutoReports/Recipes/{preset}.json`) lists a vertical's sections. It names **roles** and **slots** of the dataset's dashboard ([datasets.md](datasets.md)), never workflows or fields. So a workflow or rule that an operator adds is in the next report, and another vertical needs a recipe and no code.

| Section | Shows |
|---|---|
| `summary` | What needs attention, the rules with problems, the largest changes |
| `figures` | Rows per role, a slot's measures (by their `defaultAgg`), and with `rules` the rules' cases. Role `*` is every workflow no other figure names |
| `issues` | The [issue kinds](reports.md#issues) it lists |
| `rules` | Every rule with its question, result, chart and worst groups. A rule's `display.show` counts here too: `never` leaves it out, `problems` shows it only when something went wrong |
| `ranking` | The sources, or a slot's values, with the most rows or the highest measure |
| `breakdown` | The most common values of a slot, or of the workflow's first category |
| `coverage` | Days without data, workflows with nothing recorded, and with `sources` the sources that went silent |

A recipe with a member or a section kind that does not exist is refused at start.

- Each rule and each workflow has its own numbers. They are never added up into one total.
- When the two periods have a different number of days with data, changes compare the average day, and the report says so.
- Fields marked `personal` are never read, because everyone can read the report.

## The AI summary

After the report is saved, fbmcp-c sends its text to fbmcp-assist (`POST {Assist:BaseUrl}/internal/v1/report-summary`, with `Assist:Secret`): the calculated sentences, figures and tables, and the installation's notes for the vertical ([assistant.md](assistant.md)). The model gets no data tools. With a cloud model, this text leaves the installation.

fbmcp-assist checks that every number in the summary is in that text. A summary with another number is refused. The check covers numbers written as digits. It does not check the words around them, so the text stays marked as AI, below the calculated summary.

| `ai` | Meaning |
|---|---|
| `pending` | Not tried yet, or one try failed |
| `added` | The summary is in the report |
| `off` | AI mode is off or not connected |
| `failed` | Two tries failed. `aiNote` says why |
| `never` | The schedule asks for no AI summary |

## Settings

| Setting | Default | Meaning |
|---|---|---|
| `AutoReports:Enabled` | `true` | `false`: nothing is made by itself; `produce` still works |
| `AutoReports:IntervalSeconds` | 300 | How often due reports are looked for |
| `AutoReports:GraceHours` | 12 | How long a period waits for its last data |
| `AutoReports:MaxWaitHours` | 6 | Longest wait for running imports |
| `AutoReports:Keep` | 52 | Reports kept per schedule; 0 keeps all |
| `Assist:BaseUrl`, `Assist:Secret` | empty | fbmcp-assist and the shared secret (its `Internal:Secret`). Empty: no AI summary |
| `Assist:TimeoutSeconds` | 180 | Longest wait for one AI summary |
