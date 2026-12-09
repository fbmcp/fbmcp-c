# Dashboards

A dashboard is a user's page of tiles in the portal. Its owner may share it read-only with every signed-in user (see "Sharing"). Each tile is a **tile spec**: what to ask fbmcp-c and how to draw it. A spec holds no numbers. The portal reads the data for each tile with the user's own token when it draws the tile, so a dashboard always shows current data and only what the user may read.

Code: `src/Fbmcp.Api.Core/Dashboards/TileSpec.cs` (the spec and its rules), `src/Fbmcp.Api.Core/Dashboards/DashboardService.cs` (storage) and `src/Fbmcp.Api/Operator/DashboardEndpoints.cs` (the calls).

## Who makes specs

- The AI assistant (fbmcp-assist in fbmcp-ai) writes a spec from a question, and checks it with `POST /api/v1/tiles/check` before it shows it.
- The portal saves the specs that the user keeps, with `PUT /api/v1/dashboards/{id}`.

Both use the same rules, so a spec that the check accepts can always be saved.

## The tile spec

| Field | Kinds | Meaning |
|---|---|---|
| `kind` | all, required | `total`, `timeline`, `terminals`, `categories`, `categoryTrend`, `attribute`, `ruleOutcomes`, `ruleDurations`, `workflows`, `measures`, `measureSpread`, `attention`, `runs`, `agents` or `note` |
| `title` | all, required | 1-80 characters |
| `note` | all; required for note | A line under the title, at most 200 characters. For `note` tiles, the note itself: 1-2000 characters |
| `range` | all but status kinds; optional for measure kinds | `today`, `yesterday`, `last_week`, `last_Nd` (1-366) or `last_Nh` (1-8784), resolved in UTC when the tile is drawn |
| `from`, `to` | all but status kinds | A fixed range instead of `range`, at most 366 days |
| `workflow` | all but workflows, agents and note; required for rule kinds | Only this workflow |
| `workflows` | total, timeline, terminals, workflows, attention, runs | Only these workflows: 2-20 ids, each once, instead of `workflow` (not both). Categories, numbers and rules belong to one workflow's config, so those kinds take `workflow` only. A `workflows` tile with it shows only those rows |
| `terminal` | not categories, measure kinds or status kinds | Only this terminal |
| `compare` | total, terminals | `previousPeriod`: the range of the same length just before |
| `by` | timeline | `terminal`, `workflow`, `archive` or `file` |
| `limit` | terminals, categories, timeline, workflows, measures, attention, runs | 1-20. Default 10 (8 series for timeline, 8 items for attention and runs; for workflows, the most rows) |
| `category` | categories, categoryTrend, required | The category name |
| `attr` | attribute, required | The numeric attribute |
| `rule` | ruleOutcomes, ruleDurations, required | The rule's name, as `GET /rules` lists it ([rules.md](rules.md)) |
| `agg` | attribute, measures | attribute: `avg` (default), `min`, `max` or `last`. measures: `avg` (default), `n`, `sum`, `min`, `max`, `median` or `p90`; without `measure` only `n` (the default) |
| `measure` | measures, measureSpread (required) | A `measure` field of the workflow's dataset ([measures.md](measures.md)). Left out of `measures`: the row count |
| `dimension` | measures, measureSpread | A `dimension` field, the dataset's `subject.field`, or `@source`. Left out: every row together |
| `value` | measureSpread, required with `dimension` | The dimension value whose spread is drawn |
| `dimensionWorkflow` | measures | A second workflow, linked to `workflow` by the same subject field. `dimension` is then a dimension of that workflow, and `measure` is required: each subject's average of the measure is grouped by the subject's value of the dimension, and `agg` (`avg` default, `median`, `min`, `max`, or `n` for the subjects) is taken over the subjects of each value. The average grade per school when grades have no school field. Not in a workflow view. Chart `bar` or `table` (`pie` and `donut` with `n`) |
| `dimension2` | measures | A two-factor view: a second `dimension` field for the columns of a grid (`dimension` gives its rows). Needs `measure` and `dimension`; each cell is the `agg` (`avg` default, `median`, `min`, `max`, `n`) over the subjects with that pair of values, from `POST /measures/join` with `groupBy` and `groupBy2`. Chart `heatmap` (default) or `table` |
| `dimension2Workflow` | measures, with `dimension2` | The workflow that has `dimension2`, when it is not `workflow` or `dimensionWorkflow`'s own (linked by the same subject field) |
| `top` | measures | "Who are the best": the 1-100 subjects with the highest average of `measure` (each subject's own average), and how many of them have each value of `dimension` (also a linked workflow's, with `dimensionWorkflow`), next to the share of all subjects. Needs `measure` and `dimension`; leave `agg` out; chart `bar` (default) or `table`. From `POST /measures/join` with `groupBy`, `sort` and `top` |
| `text` | timeline, attribute | Text the raw line contains |
| `chart` | all but status kinds | How to draw the data; leave it out for the kind's usual chart. See "Charts" |

A rule tile names its workflow too, because two workflows can have rules of the same name.

The **measure kinds** (`measures`, `measureSpread`) read one workflow's dataset measures, so `workflow` is required. Their
range is optional: without one they read every row, with or without a time. With one, the portal reads the UTC days it
covers, and rows without a time are left out. fbmcp-c checks that the fields are a measure or dimension of the dataset
when the spec is a workflow view ([configs.md](configs.md)); on a dashboard, a wrong field shows as a tile that cannot read
its data.

Give `range`, or `from` and `to`, except for the **status kinds** (`attention`, `runs`, `agents`, `note`): they show the present state or a text, so they take no range, terminal or chart. A field that the kind does not use is an error, not ignored. Unknown fields are errors too.

| Kind | The portal reads |
|---|---|
| `total` | `GET /summaries/totals?by=day` (and the period before, for `compare`) |
| `timeline` | `GET /rows/histogram` |
| `terminals` | `GET /summaries/totals?by=terminal` |
| `categories` | `GET /categories` |
| `categoryTrend` | `GET /categories/totals?by=day` |
| `attribute` | `GET /rows/series` |
| `ruleOutcomes` | `GET /rules/totals?by=day,outcome` for 3 days or more, `GET /rules/histogram?by=outcome` for less |
| `ruleDurations` | `GET /rules/durations` (p50, p95 and p99 per bucket) |
| `workflows` | Every workflow as one row of cells over time, each cell against that workflow's own usual, the most unusual first: `GET /summaries/totals?by=workflow,day` for 3 days or more, `GET /rows/histogram?by=workflow` for less, one request for all workflows (and the same buckets the day before) |
| `attention` | What needs attention in the last 24 hours, worst first, like the portal's Overview: `GET /summaries/totals`, `GET /rows/histogram`, `GET /rules/totals`, `GET /agents`, `GET /work` |
| `runs` | The newest runs and their status: `GET /work` |
| `agents` | The agents, online or not: `GET /agents` |
| `note` | Nothing: the tile shows `note` |
| `measures` | `GET /measures` (the dimension values by the tile's value; percentiles rank the largest groups); with `dimensionWorkflow`, `POST /measures/join` with `groupBy` ([measures.md](measures.md)) |
| `measureSpread` | `GET /measures/distribution` |

## Folders

A dashboard may sit in a folder, a plain label the portal groups its dashboard picker by. Send `folder` on every save, like
`filters` (a save replaces the whole dashboard, so a left-out `folder` takes it out). The name is trimmed and blanks inside
it become one space; empty or blank means none. At most 40 characters, no control characters (else 422 on `folder`).
Folders hold nothing else: there is no folder list or folder permission, the portal builds its list from the dashboards it
may read. The folder is the owner's: a user with edit access cannot change it, and the stored one stays.

## Charts

`kind` says what the portal reads; `chart` says how it draws it. Not every chart fits every kind of data:

| Kind | Charts (the first is the usual one) |
|---|---|
| `total` | `number` |
| `timeline`, `categoryTrend` | `bar` (stacked columns), `line`, `area`, `pie`, `donut`, `histogram`, `heatmap`, `table` |
| `attribute` | `line`, `area`, `bar`, `histogram`, `heatmap`, `table` (no pie or donut: averages do not add up) |
| `terminals`, `categories` | `bar` (a ranked list), `pie`, `donut`, `histogram`, `table` |
| `ruleOutcomes` | `bar` (stacked columns, one color per outcome), `line`, `area`, `pie`, `donut`, `heatmap`, `table` |
| `ruleDurations` | `line`, `area`, `bar`, `table` (percentiles do not add up, so no pie, donut, histogram or heatmap) |
| `workflows` | `heatmap` (each row against its own usual; no other chart reads that way) |
| `measures` | `bar` (a ranked list), `spread` (each value's agg as a dot on a bar from its p10 to its p90; needs a `measure` and an agg other than `n` and `sum`), `table`, and `pie` and `donut` only for the row count, `n` or `sum` (averages, extremes and percentiles do not add up) |
| `measureSpread` | `histogram` (value bands), `table` (count, mean, extremes and percentiles) |

- `pie` and `donut` show each series' sum over the range (or each row of a ranking) as a share.
- `histogram` shows how the values spread: how many buckets (days, hours) or rows fall in each value band.
- `heatmap` shows series by time as shaded cells, for example `timeline` with `by: terminal`.

A chart that does not fit the kind is a 400 that names the charts that do.

## Calls (role `viewer`)

| Call | Does |
|---|---|
| `GET /api/v1/dashboards` | The user's own dashboards (oldest first), then those shared with them by name or with everyone (oldest first) |
| `POST /api/v1/dashboards` | Creates one: `{title, tiles, filters, visibility, folder}` (`filters`, `visibility` and `folder` optional). 201 with an `ETag`. 409 past 50 dashboards |
| `GET /api/v1/dashboards/{id}` | One of the user's dashboards, or one shared with them, with an `ETag` |
| `PUT /api/v1/dashboards/{id}` | Replaces the title, tiles, filters (left out: none), visibility (left out: private) and folder (left out: none). With `If-Match`, 412 when it changed since. The owner changes all of it; a user with edit access changes the title, tiles and filters (not the visibility or the folder). A dashboard someone can only read: 403 |
| `DELETE /api/v1/dashboards/{id}` | Deletes it, with its shares. Owner only: for anyone who can only read or edit it, 403 |
| `GET /api/v1/dashboards/{id}/shares` | The users it is shared with: `[{userId, name, access}]`. Owner only: 403 for others who can read it, 404 otherwise |
| `PUT /api/v1/dashboards/{id}/shares` | Replaces them: `{shares: [{userId, access}]}`, `access` is `view` or `edit`, at most 50. Owner only. 400 for a user who never signed in, the owner, a duplicate or another access |
| `GET /api/v1/users?q=` | Users who have signed in to the portal, whose name contains `q`: `[{userId, name}]`, 20 at most, never the caller |
| `POST /api/v1/tiles/check` | Checks one spec. 200 with the spec and its defaults, or 400 with the wrong fields. A `measures` or `measureSpread` tile also has its `measure` and `dimension` checked against the workflow's dataset (`TileFields`): a field of another workflow is refused with the workflow that has it ("set dimensionWorkflow to school-students"), so no tile is saved that would draw "no rows" |

- A tile is `{id, width, spec}`: `id` is 1-64 letters, digits, `_` or `-`, unique in the dashboard; `width` is 1-12 columns of a 12-column grid (3 = a quarter, 4 = a third, 6 = a half, 12 = the whole row); `height` is 4-24 rows of 40 px, or null for as tall as the tile's content. At most 24 tiles. Widths saved before the 12-column grid were multiplied by 4 (migration `DashboardGrid12`). Saved `coverage` tiles were deleted when that kind was dropped (migration `RemoveCoverageTiles`).
- Another user's private dashboard is a 404, never a 403.
- Errors are field paths, for example `tiles[1].spec.range`. The text says what the field takes, so a model can fix it.
- Dashboard changes are not written to `portal_actions`: they change only the user's own view. Sharing changes are (see Sharing).

## Sharing

A dashboard is private to its owner until the owner shares it, in either or both of two ways:

- **With named users**, each as `view` (read) or `edit` (read, and change the title, tiles and filters). `PUT .../shares`
  replaces the list. The users come from `GET /users`: everyone who has signed in to the portal (`portal_users`, written
  by `GET /me`, which the portal calls at sign-in), so someone who never signed in cannot be picked.
- **With everyone**: `visibility: everyone`, every signed-in user reads it.

Only the owner shares, stops sharing or deletes a dashboard, and only the owner changes `visibility` or the shares; a user
with edit access who sends a different `visibility` keeps the stored one, and the owner's name does not change when they
save. Someone with both a named share and `everyone` gets the named access, so `edit` beats the read-only default. A
dashboard in a response says what the caller may do (`access`: `owner`, `edit` or `view`), whether it is theirs (`mine`),
whose it is (`ownerName`, the owner's name when they last saved it), and, for the owner, how many users it is shared with
(`sharedWith`). Sharing changes are written to `portal_actions` (`dashboard.shared`). The 50-dashboard limit counts only
the user's own.

Others read a shared dashboard's tiles with their own token, so each sees only the data they may read. Two people saving at
once is the usual `If-Match` case: the second gets a 412.

## Filters

A dashboard can save its filter bar: `filters` is `{range, from, to, workflow, workflows, terminal}`, every field optional
(`DashboardFilters`, `DashboardService.CheckFilters`). It holds one time, workflow and terminal for the tiles that
have none of their own. fbmcp-c only stores and checks it; the portal applies it when it draws the tiles, and the
tiles' specs stay as saved (daph: `docs/features/dashboards.md`).

- `range` takes the same values as a tile's; or give `from` and `to` (at most 366 days), not both.
- `workflow` is at most 128 characters, `terminal` at most 256. Blank fields are left out.
- `workflows` is a set of 2-20 workflow ids, each once, instead of `workflow` (not both). An empty list is left out.
- Saving a dashboard (`POST`, `PUT`) ignores fields it does not know, like the rest of the operator API; only
  `POST /tiles/check` refuses them. A portal newer than this server must check a tile before saving it.
- Filters that set nothing are stored and returned as `null`.
- Errors are field paths like `filters.range`.

## Table

`dashboards`: `id` (UUID v7), `owner_id` (the Keycloak `sub`), `title`, `owner_name`, `visibility` (`private` or `everyone`; migration `SharedDashboards`), `folder` (nullable, at most 40 characters; migration `DashboardFolders`), `tiles` (jsonb), `filters` (jsonb, null when none; migration `DashboardFilters`), `version` (goes up on each change; the ETag is `"d{version}"`), `created_at`, `updated_at`. Index on `owner_id`.

`dashboard_shares`: `dashboard_id` (cascade delete), `user_id`, `access` (`view` or `edit`), `created_at`; primary key `(dashboard_id, user_id)`, index on `user_id` (migration `DashboardShares`). `portal_users`: `user_id` (the Keycloak `sub`), `name`, `last_seen_at`.
