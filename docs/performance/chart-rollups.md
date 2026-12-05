# Charts from rollups, not rows

**Goal:** a chart over millions of rows returns a few hundred numbers without reading the rows. Code: `src/Fbmcp.Api.Core/Search/RowHistogramService.cs` and `RowSeriesService.cs`.

## Per-minute rollups

Each segment carries, in its uncompressed metadata, its row count per minute and, per numeric attribute and minute, count, min, max, sum, first and last value. Ingest copies them into `row_rollup_1m` and `row_rollup_num_1m` in the same transaction as the segment (`src/Fbmcp.Api.Core/Segments/SegmentStore.cs:63`). A rule segment's bookkeeping columns are left out of `row_rollup_num_1m` ([../features/rules.md](../features/rules.md)).

A histogram or series request is split in three (`RowHistogramService.cs:88`):

```
from ─┬─ partial minute ─┬────────── whole minutes ──────────┬─ partial minute ─┬─ to
      │  decode segments │  SUM over row_rollup_1m, GROUP BY │  decode segments │
```

- Whole minutes are one `GROUP BY` over the rollups. With a terminal, archive or file split it joins `sources`.
- Only the partial minutes at the edges decode segments.
- Buckets under a minute, and any `text` or `attrs` filter, decode segments for the whole range, because rollups cannot answer them.

For series, first and last values are kept with their time and row id, so merging minutes into a bucket picks the true first and last row (`RowSeriesService.cs:147`). First, last, min and max per bucket are what a line chart needs (M4).

The rollup tables are append-only; readers add duplicates up with `sum`, so ingest never updates a rollup row.

## A fixed ladder of bucket widths

Widths come from a ladder: 1, 2, 5, 10, 15, 30 s, 1, 2, 5, 10, 15, 30 min, 1, 2, 3, 6, 12 h, 1, 2, 7 days (`RowHistogramService.cs:43`). Bucket edges are aligned to the Unix epoch. So when the portal pans, the same range gives the same buckets, and requests repeat exactly. Every width of a minute or more is a whole number of minutes, which is what lets rollups fill whole buckets.

## Answers cached until rows change

`ChartCache` (`src/Fbmcp.Api/Operator/ChartCache.cs`):

- The ETag is the store's version plus a hash of the path and query. The version changes each time ingest stores rows (`SegmentCatalog.Bump`).
- A request with a matching `If-None-Match` gets 304 without any query.
- Answers are kept in memory, up to 512 entries; all are dropped when the version changes. Another page asking the same question is answered from memory.
- `Cache-Control: no-cache` makes browsers ask every time, which is cheap because of the ETag.

## Summaries for the overview

The widest views (days, weeks) do not touch rows at all: they add up `run_summaries` in SQL ([../features/summaries.md](../features/summaries.md)).
