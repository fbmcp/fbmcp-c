# The ingest path

Many agents' rows are accepted at once without the database becoming the bottleneck, and a retried request is never stored twice.

## Tactics

| Tactic | Effect |
|---|---|
| Binary `COPY` | Segments and both rollups are written with Npgsql's binary importer, not one `INSERT` per row. |
| One check per request | Run ownership is checked once per request, outside the COPY transaction. No per-row foreign key. |
| Atomic counter update | `row_count = row_count + n` at the end of the transaction, without locking the run first, so concurrent requests of one run do not wait for each other. |
| Capped writers | At most `Ingest:Writers` (4) COPYs at once; more requests wait. |
| Cached source keys | A process-wide dictionary. Only new sources hit the database, in one `INSERT ... SELECT unnest(...)` and one `SELECT`. |
| Cached partitions | Known days are in memory. A missing day creates its whole month, because creating a partition waits for the COPYs in flight. An advisory lock serializes this across fbmcp-c instances. |
| Ids in one round trip | `nextval` for every segment of the request in one query; the sequence caches 100 values. |
| De-duplication in the transaction | `INSERT ... ON CONFLICT DO NOTHING` on (`run_id`, `kind`, `request`) is the first statement. A retry stops there. |
| No JSON tree | `/ingest/rows` reads the body with `JsonDocument`/`JsonElement`, not a `JsonNode` tree. |
| Segment bodies read once | The body is copied into one buffer sized from `Content-Length` and parsed in place as a span. |
| Compressed bodies | Request decompression accepts gzip bodies. |
| Append-only, analyzed daily | Segments and rollups are only inserted, so there is nothing to vacuum during a load; statistics are refreshed once per maintenance pass. |

## Memory

- A segment request lives in memory once: the body buffer, plus one copy of each segment's compressed bytes. The 32 MB body limit bounds it.
- JSON rows are parsed once, then encoded one segment at a time; each builder is sized for one segment of up to 1,000 rows.

## On the agent side

The agent caps requests in flight per process (`FBMCP_SEGMENT_WINDOW`, default 16) and sends up to 16 segments per request, flushing after 250 ms. A retry reuses the request number, which fbmcp-c de-duplicates.
