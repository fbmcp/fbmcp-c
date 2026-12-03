# Row search over segments

**Goal:** show a page of the newest matching rows, and a total, while decoding as few segments as possible. Code: `src/Fbmcp.Api.Core/Search/RowSearchService.cs` and `SegmentQuery.cs`.

## Skip what cannot match

`CompiledFilter.Where` (`SegmentQuery.cs:83`) builds SQL over segment metadata only:

- run, workflow and source keys use the B-tree indexes;
- a time range compares `ts_min`/`ts_max` and `event_day`, so PostgreSQL prunes day partitions;
- an attribute filter `{"level":"ERROR"}` becomes `tags @> ARRAY['level␟ERROR']` (␟ is U+001F), which the GIN index answers. A segment whose value set lacks `ERROR` is never read. Attributes with more than 32 values are "open" and always pass this step.

## Read newest first, stop early

- Candidates come in batches of 32, ordered by `ts_max DESC, seg_id DESC` with a keyset (`(ts_max, seg_id) < (...)`), not `OFFSET` (`SegmentQuery.cs:283`).
- A batch is decoded on two threads (`QueryParallelism = 2`).
- A matched row is final once it is newer than the newest row of any unread segment. The loop stops when the page is full of final rows (`RowSearchService.cs:63`).
- Kept hits are trimmed to what the page can still need when they grow past `4 × want + 4096`.

## Totals without decoding

- No `text` or `attrs` filter: the total is `sum(row_count)` (or `sum(timed_rows)` of segments wholly inside the time range) in SQL. Only segments cut by the range edges are decoded and counted (`RowSearchService.cs:122`).
- With a row filter: a segment whose value set is exactly the wanted value and lies inside the range counts whole, without decoding (`CompiledFilter.NoRowCheck`). Others are decoded. Counting stops at 10,000, like Elasticsearch's `track_total_hits`.

## Decoding cheaply

- `SegmentData.Decode` (`src/Fbmcp.Api.Core/Segments/SegmentData.cs:72`) decompresses into one buffer of the known size and records offsets. A raw line or attribute is a span into that buffer; strings are made only for rows that are returned.
- Text search on ASCII needles scans bytes with `IndexOfAny` for the first letter in both cases and compares with `Ascii.EqualsIgnoreCase`, without decoding UTF-8 (`SegmentQuery.cs:185`).
- `ScanAsync` streams candidates with `SequentialAccess` and reads the `data` column only for segments that must be decoded (`SegmentQuery.cs:388`).
- A bounded channel feeds two workers; a process-wide semaphore (half the cores, at least 2) caps decodes across all queries, so one query cannot take every core (`SegmentQuery.cs:214`).
- Source names are cached in memory (`SegmentCatalog`), so rows are named without a join.

## One row

`GET /api/v1/rows/{id}`: the id is `seg_id × 1024 + position`. One primary-key lookup and one decode (`RowSearchService.cs:162`).
