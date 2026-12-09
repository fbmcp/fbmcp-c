# Row queries: search, histogram, series, attributes

The portal reads matched rows four ways. All take the same filters and read the segment store. Code: `src/Fbmcp.Api.Core/Search/`. Role: `viewer`.

## Filters

| Parameter | Matches |
|---|---|
| `runId`, `workflow` | Exact. `workflow` may list several ids separated by commas: any of them. |
| `terminal`, `archive`, `file` | Exact, looked up in `sources` first. |
| `from`, `to` | Event time, `[from, to)`. Rows without a time never match a time range. |
| `text` | Text the raw line contains, ignoring case. |
| `attrs` | A JSON object every attribute of which must equal the row's, e.g. `{"level":"ERROR"}`. Users who are not admins get 400 for a personal field ([datasets.md](datasets.md)). |
| `rule` | Which rows: empty (the default) for match rows, or a rule's name for its rule rows ([rules.md](rules.md)). The two never mix. |

`CompiledFilter` (`src/Fbmcp.Api.Core/Search/SegmentQuery.cs:31`) turns a filter into two parts: SQL that picks candidate segments by their metadata, and a per-row check run on decoded segments.

## Search (`GET /api/v1/rows`)

Rows newest first; rows without a time come before them. Paged with `page` and `pageSize`.

- Candidate segments are read newest first (`ts_max`, then `seg_id`) in batches of 32 and decoded two at a time. A row is final when no unread segment can hold a newer one (`RowSearchService.cs:59`).
- `total` is exact from segment counts when only whole-segment filters apply. With `text` or `attrs` it is counted up to 10,000 (`RowSearchService.MaxCountedTotal`).

`GET /api/v1/rows/{id}` returns one row. The id is `seg_id × 1024 + position`, so it decodes one segment.

Personal fields are masked for users who are not admins, and the row's `masked` list names them ([datasets.md](datasets.md)).

Every row carries `rule`: '' for a match row, the rule's name for a rule row. The portal uses it to show a rule row's outcome and steps.

## Histogram (`GET /api/v1/rows/histogram`)

Rows counted per time bucket. `from` and `to` are required.

| Parameter | Meaning |
|---|---|
| `buckets` | At most this many buckets (1 to 2000, default 200). |
| `by` | Split into series by `terminal`, `workflow`, `archive` or `file`, or none. |
| `maxSeries` | 1 to 20 (default 8), or 1 to 200 with `by=workflow`, so a portal can ask for every workflow at once. Smaller series are added up into one series with a null key. |

The bucket width is the narrowest step of a fixed ladder (1 s, 2 s, 5 s, ... 1 day, 2 days, 7 days) that fits, and bucket edges are aligned to the Unix epoch (`RowHistogramService.cs:43`). Example answer:

```json
{"start":"2026-11-30T00:00:00Z","bucketSeconds":600,"buckets":144,"total":51234,
 "series":[{"key":"T42","total":9120,"counts":[0,3,7, ...]}, ...]}
```

## Series (`GET /api/v1/rows/series`)

A numeric attribute (`attr`) per bucket: `counts`, `min`, `max`, `avg`, `first`, `last`. Empty buckets have count 0 and null values. `buckets` is 1 to 4000 (default 400). First, last, min and max per bucket are enough to draw the same line as every row would (the M4 method). An attribute value counts when it is numeric text (`SegmentFormat.TryNumber`).

## Attributes (`GET /api/v1/rows/attrs`)

The numeric attributes the matching rows have, most values first: what the portal offers to chart, so nobody has to guess attribute names. `from` and `to` are required. `text` and `attrs` filters are not supported here — they would decode every segment. Example answer:

```json
[{"attr":"duration_ms","count":51234,"min":3,"max":9800},{"attr":"latency","count":9120,"min":35,"max":40}]
```

An attribute appears when at least one of its values in the range is numeric text (`SegmentFormat.TryNumber`), the same rule the series endpoint counts by. Whole minutes come from the per-minute numeric rollups; the partial minutes at the edges decode segments (`RowAttrsService.cs`). Chart answers carry an ETag like the histogram and series.

## Where the numbers come from

Whole minutes are read from the per-minute rollups. Partial minutes at the edges, buckets under a minute, and any `text` or `attrs` filter decode segments instead. Chart answers carry an ETag and are cached until rows are stored. See [../performance/chart-rollups.md](../performance/chart-rollups.md) and [../performance/row-search.md](../performance/row-search.md).
