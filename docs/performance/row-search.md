# Row search over segments

A page of the newest matching rows, and a total, with as few decoded segments as possible.

## Skip what cannot match

A filter is compiled to SQL over segment metadata only:

- run, workflow and source keys use the B-tree indexes;
- a time range compares `ts_min`/`ts_max` and `event_day`, so PostgreSQL prunes month partitions. A segment holds one day, so its `ts_max` is before the end of the last day asked for: the `ts_max` indexes read only those days of a month. A statement covers at most 12 months, so a long history cannot exhaust the lock table;
- an attribute filter `{"level":"ERROR"}` becomes `tags @> ARRAY['level␟ERROR']` (␟ is U+001F), which the GIN index answers. A segment whose value set lacks `ERROR` is never read. Attributes with more than 32 values are "open" and always pass this step.

## Read newest first, stop early

- Candidates come in batches of 32, ordered by `ts_max DESC, seg_id DESC` with a keyset, not `OFFSET`.
- A batch is decoded on two threads.
- A matched row is final once it is newer than the newest row of any unread segment. The loop stops when the page is full of final rows.
- Kept hits are trimmed to what the page can still need when they grow past `4 × want + 4096`.

## Totals without decoding

- No `text` or `attrs` filter: the total is `sum(row_count)` (or `sum(timed_rows)` of segments wholly inside the time range) in SQL. Only segments cut by the range edges are decoded and counted.
- With a row filter: a segment whose value set is exactly the wanted value and lies inside the range counts whole, without decoding. Others are decoded. Counting stops at 10,000.

## Decoding cheaply

- A segment is decompressed into one buffer of the known size, and offsets are recorded. A raw line or attribute is a span into that buffer; strings are made only for rows that are returned.
- Text search on ASCII needles scans bytes with `IndexOfAny` for the first letter in both cases and compares with `Ascii.EqualsIgnoreCase`, without decoding UTF-8.
- Candidates are streamed with `SequentialAccess`, and the `data` column is read only for segments that must be decoded.
- A bounded channel feeds two workers; a process-wide semaphore (half the cores, at least 2) caps decodes across all queries.
- Source names are cached in memory, so rows are named without a join.

## One row

`GET /api/v1/rows/{id}`: the id is `seg_id × 1024 + position`. One primary-key lookup and one decode.
