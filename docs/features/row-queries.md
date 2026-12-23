# Row queries: search, histogram, series, attributes

The portal reads matched rows four ways. All take the same filters and read the segment store. Role: `viewer`.

## Filters

| Parameter | Matches |
|---|---|
| `runId`, `workflow` | Exact. `workflow` may list several ids separated by commas. |
| `terminal`, `archive`, `file` | Exact, looked up in `sources` first. |
| `from`, `to` | Event time, `[from, to)`. Rows without a time never match a time range. |
| `text` | Text the raw line contains, ignoring case. |
| `attrs` | A JSON object every attribute of which must equal the row's. A personal field is a 400 for non-admins ([datasets.md](datasets.md)). |
| `filters` | A JSON list of conditions, `[{"field","op","value"}]`, with the operators of `POST /query`: `eq`, `neq`, `in` (`values`), `range` (`min`, `max`), `contains`, `isNull`, `notNull`. `@source` is the terminal. A condition that cannot be used is a 400, never ignored. |
| `rule` | `''` (default) for match rows, or a rule's name for its rule rows ([rules.md](rules.md)). The two never mix. |

A filter becomes SQL over segment metadata plus a per-row check run on decoded segments.

## Search (`GET /api/v1/rows`)

Rows newest first; rows without a time come before them. Paged with `page` and `pageSize`.

- Candidate segments are read newest first and decoded two at a time. A row is final when no unread segment can hold a newer one.
- `total` is exact from segment counts when only whole-segment filters apply. With `text` or `attrs` it is counted up to 10,000.

`GET /api/v1/rows/{id}` returns one row: the id is `seg_id × 1024 + position`, so one segment is decoded. Personal fields are masked for non-admins ([datasets.md](datasets.md)), and every row carries `rule`.

## Histogram (`GET /api/v1/rows/histogram`)

Rows counted per time bucket. `from` and `to` are required.

| Parameter | Meaning |
|---|---|
| `buckets` | At most this many buckets (1 to 2000, default 200) |
| `by` | Split into series by `terminal`, `workflow`, `archive` or `file` |
| `maxSeries` | 1 to 20 (default 8), or 1 to 200 with `by=workflow`. Smaller series are added into one with a null key |

The bucket width is the narrowest step of a fixed ladder (1 s, 2 s, 5 s, ... 7 days), and edges are aligned to the Unix epoch.

## Series (`GET /api/v1/rows/series`)

A numeric attribute (`attr`) per bucket: `counts`, `min`, `max`, `avg`, `first`, `last`. Empty buckets have count 0 and null values. `buckets` is 1 to 4000 (default 400). A value counts when it is numeric text.

## Attributes (`GET /api/v1/rows/attrs`)

The numeric attributes the matching rows have, most values first: what the portal offers to chart. `from` and `to` are required; `text` and `attrs` filters are not supported. An attribute appears when at least one of its values is numeric text.

## Where the numbers come from

Whole minutes are read from the per-minute rollups. Partial minutes at the edges, buckets under a minute, and any `text` or `attrs` filter decode segments. Chart answers carry an ETag and are cached until rows are stored ([../performance/chart-rollups.md](../performance/chart-rollups.md), [../performance/row-search.md](../performance/row-search.md)).
