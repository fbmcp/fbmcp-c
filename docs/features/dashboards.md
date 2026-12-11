# Dashboards

A dashboard is a user's page of tiles in the portal. Each tile is a **tile spec**: what to ask fbmcp-c and how to draw it. A spec holds no numbers; the portal reads the data with the user's own token, so a dashboard shows only what the user may read.

## The tile spec

| Field | Kinds | Meaning |
|---|---|---|
| `kind` | all, required | `total`, `timeline`, `terminals`, `categories`, `categoryTrend`, `attribute`, `ruleOutcomes`, `ruleDurations`, `workflows`, `measures`, `measureSpread`, `attention`, `runs`, `agents` or `note` |
| `title` | all, required | 1-80 characters |
| `note` | all; required for note | A line under the title, at most 200 characters. For `note` tiles, the note itself: 1-2000 characters |
| `range` | all but status kinds | `today`, `yesterday`, `last_week`, `last_Nd` (1-366) or `last_Nh` (1-8784), in UTC |
| `from`, `to` | all but status kinds | A fixed range instead of `range`, at most 366 days |
| `workflow` | most kinds; required for rule kinds | Only this workflow |
| `workflows` | total, timeline, terminals, workflows, attention, runs | 2-20 workflow ids instead of `workflow` |
| `terminal` | most kinds | Only this terminal |
| `compare` | total, terminals | `previousPeriod`: the range of the same length just before |
| `by` | timeline | `terminal`, `workflow`, `archive` or `file` |
| `limit` | terminals, categories, timeline, workflows, measures, attention, runs | 1-20 |
| `text` | timeline, attribute | Text the raw line contains |
| `category` | categories, categoryTrend, required | The category name |
| `attr` | attribute, required | The numeric attribute |
| `rule` | rule kinds, required | The rule's name ([rules.md](rules.md)) |
| `agg` | attribute, measures | attribute: `avg`, `min`, `max`, `last`. measures: `avg`, `n`, `sum`, `min`, `max`, `median`, `p90` |
| `measure` | measures, measureSpread | A `measure` field of the dataset; left out of `measures`: the row count |
| `dimension` | measures, measureSpread | A `dimension` field, the subject field, or `@source` |
| `value` | measureSpread, required with `dimension` | The dimension value whose spread is drawn |
| `dimensionWorkflow`, `dimension2`, `dimension2Workflow`, `top` | measures | Linked workflows and multi-factor views ([measures.md](measures.md)) |
| `chart` | all but status kinds | How to draw the data |
| `thresholds` | attention, workflows | This tile's own thresholds, by the same names as a workflow's (`eventsRatio`, `failMin`, …); they win over the workflow's and the defaults. `workflows` takes only `eventsRatio` and `eventsMinExtra` |

The **measure kinds** read one workflow's dataset measures, so `workflow` is required. Their range is optional. The **status kinds** (`attention`, `runs`, `agents`, `note`) take no range, terminal or chart. A field the kind does not use is an error, and so is an unknown field.

| Kind | The portal reads |
|---|---|
| `total` | `GET /summaries/totals?by=day` |
| `timeline` | `GET /rows/histogram` |
| `terminals` | `GET /summaries/totals?by=terminal` |
| `categories` | `GET /categories` |
| `categoryTrend` | `GET /categories/totals?by=day` |
| `attribute` | `GET /rows/series` |
| `ruleOutcomes` | `GET /rules/totals` or `GET /rules/histogram` |
| `ruleDurations` | `GET /rules/durations` |
| `workflows` | Each workflow as a row of cells over time, against its own usual |
| `attention` | What needs attention in the last 24 hours |
| `runs` | `GET /work` |
| `agents` | `GET /agents` |
| `note` | Nothing; the tile shows `note` |
| `measures` | `GET /measures`, or `POST /measures/join` |
| `measureSpread` | `GET /measures/distribution` |

A chart that does not fit the kind is a 400 that names the charts that do.

## Calls (role `viewer`)

| Call | Does |
|---|---|
| `GET /api/v1/dashboards` | The user's dashboards, then those shared with them |
| `POST /api/v1/dashboards` | Creates one: `{title, tiles, filters, visibility, folder}`. 201 with an `ETag`. 409 past 50 dashboards |
| `GET /api/v1/dashboards/{id}` | One dashboard the user may read, with an `ETag` |
| `PUT /api/v1/dashboards/{id}` | Replaces the content, with `If-Match` (412 when changed) |
| `DELETE /api/v1/dashboards/{id}` | Deletes it and its shares. Owner only |
| `GET`, `PUT /api/v1/dashboards/{id}/shares` | Reads or replaces the users it is shared with. Owner only |
| `GET /api/v1/users?q=` | Users who have signed in, whose name contains `q` |
| `POST /api/v1/tiles/check` | Checks one spec; 200 with its defaults, or 400 with the wrong fields |

A tile is `{id, width, spec}`: `id` is unique in the dashboard; `width` is 1-12 grid columns; `height` is 4-24 rows of 40 px or null. At most 24 tiles. Another user's private dashboard is a 404, never a 403. Errors are field paths such as `tiles[1].spec.range`. Dashboard changes are not written to `portal_actions`; sharing changes are.

## Sharing

A dashboard is private to its owner until the owner shares it:

- **With named users**, each as `view` or `edit`.
- **With everyone**: `visibility: everyone`, every signed-in user reads it.

Only the owner shares or deletes a dashboard, and only the owner changes `visibility` or the shares. A named share beats the read-only default, so `edit` wins over `everyone`. A dashboard says what the caller may do (`access`), whether it is theirs (`mine`), whose it is (`ownerName`) and, for the owner, how many users it is shared with (`sharedWith`). The 50-dashboard limit counts only the user's own.

## Filters

A dashboard can save its filter bar: `filters` is `{range, from, to, workflow, workflows, terminal}`, every field optional. It holds one time, workflow and terminal for the tiles that have none of their own. fbmcp-c only stores and checks it; the portal applies it when it draws the tiles.

## Storage

`dashboards`: `owner_id`, `title`, `owner_name`, `visibility`, `folder`, `tiles`, `filters`, `version` (the ETag is `"d{version}"`), timestamps. `dashboard_shares`: `dashboard_id`, `user_id`, `user_name`, `access`.
