# Dashboards

A dashboard is a user's own page of tiles in the portal's AI mode. Each tile is a **tile spec**: what to ask fbmcp-c and how to draw it. A spec holds no numbers. The portal reads the data for each tile with the user's own token when it draws the tile, so a dashboard always shows current data and only what the user may read.

Code: `src/Fbmcp.Api.Core/Dashboards/TileSpec.cs` (the spec and its rules), `src/Fbmcp.Api.Core/Dashboards/DashboardService.cs` (storage) and `src/Fbmcp.Api/Operator/DashboardEndpoints.cs` (the calls).

## Who makes specs

- The AI assistant (fbmcp-assist in fbmcp-ai) writes a spec from a question, and checks it with `POST /api/v1/tiles/check` before it shows it.
- The portal saves the specs that the user keeps, with `PUT /api/v1/dashboards/{id}`.

Both use the same rules, so a spec that the check accepts can always be saved.

## The tile spec

| Field | Kinds | Meaning |
|---|---|---|
| `kind` | all, required | `total`, `timeline`, `terminals`, `categories`, `categoryTrend` or `attribute` |
| `title` | all, required | 1-80 characters |
| `note` | all | A line under the title, at most 200 characters |
| `range` | all | `today`, `yesterday`, `last_week`, `last_Nd` (1-366) or `last_Nh` (1-8784), resolved in UTC when the tile is drawn |
| `from`, `to` | all | A fixed range instead of `range`, at most 366 days |
| `workflow` | all | Only this workflow |
| `terminal` | not categories | Only this terminal |
| `compare` | total, terminals | `previousPeriod`: the range of the same length just before |
| `by` | timeline | `terminal`, `workflow`, `archive` or `file` |
| `limit` | terminals, categories, timeline | 1-20. Default 10 (8 series for timeline) |
| `category` | categories, categoryTrend, required | The category name |
| `attr` | attribute, required | The numeric attribute |
| `agg` | attribute | `avg` (default), `min`, `max` or `last` |
| `text` | timeline, attribute | Text the raw line contains |
| `chart` | all | How to draw the data; leave it out for the kind's usual chart. See "Charts" |

Give `range`, or `from` and `to`. A field that the kind does not use is an error, not ignored. Unknown fields are errors too.

| Kind | The portal reads |
|---|---|
| `total` | `GET /summaries/totals?by=day` (and the period before, for `compare`) |
| `timeline` | `GET /rows/histogram` |
| `terminals` | `GET /summaries/totals?by=terminal` |
| `categories` | `GET /categories` |
| `categoryTrend` | `GET /categories/totals?by=day` |
| `attribute` | `GET /rows/series` |

## Charts

`kind` says what the portal reads; `chart` says how it draws it. Not every chart fits every kind of data:

| Kind | Charts (the first is the usual one) |
|---|---|
| `total` | `number` |
| `timeline`, `categoryTrend` | `bar` (stacked columns), `line`, `area`, `pie`, `donut`, `histogram`, `heatmap`, `table` |
| `attribute` | `line`, `area`, `bar`, `histogram`, `heatmap`, `table` (no pie or donut: averages do not add up) |
| `terminals`, `categories` | `bar` (a ranked list), `pie`, `donut`, `histogram`, `table` |

- `pie` and `donut` show each series' sum over the range (or each row of a ranking) as a share.
- `histogram` shows how the values spread: how many buckets (days, hours) or rows fall in each value band.
- `heatmap` shows series by time as shaded cells, for example `timeline` with `by: terminal`.

A chart that does not fit the kind is a 400 that names the charts that do.

## Calls (role `viewer`)

| Call | Does |
|---|---|
| `GET /api/v1/dashboards` | The user's dashboards, oldest first |
| `POST /api/v1/dashboards` | Creates one: `{title, tiles}`. 201 with an `ETag`. 409 past 50 dashboards |
| `GET /api/v1/dashboards/{id}` | One dashboard, with an `ETag` |
| `PUT /api/v1/dashboards/{id}` | Replaces the title and tiles. With `If-Match`, 412 when it changed since |
| `DELETE /api/v1/dashboards/{id}` | Deletes it |
| `POST /api/v1/tiles/check` | Checks one spec. 200 with the spec and its defaults, or 400 with the wrong fields |

- A tile is `{id, width, spec}`: `id` is 1-64 letters, digits, `_` or `-`, unique in the dashboard; `width` is 1-12 columns of a 12-column grid (3 = a quarter, 4 = a third, 6 = a half, 12 = the whole row); `height` is 4-24 rows of 40 px, or null for as tall as the tile's content. At most 24 tiles. Widths saved before the 12-column grid were multiplied by 4 (migration `DashboardGrid12`).
- A dashboard of another user is a 404, never a 403.
- Errors are field paths, for example `tiles[1].spec.range`. The text says what the field takes, so a model can fix it.
- Dashboard changes are not written to `portal_actions`: they change only the user's own view.

## Table

`dashboards`: `id` (UUID v7), `owner_id` (the Keycloak `sub`), `title`, `tiles` (jsonb), `version` (goes up on each change; the ETag is `"d{version}"`), `created_at`, `updated_at`. Index on `owner_id`.
