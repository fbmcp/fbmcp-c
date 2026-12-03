# The ingest path

**Goal:** accept many agents' rows at once without the database becoming the bottleneck, and without storing a retried request twice. Code: `src/Fbmcp.Api.Core/Ingest/IngestService.cs:83` and `src/Fbmcp.Api.Core/Segments/`.

## Tactics

| Tactic | Where | Effect |
|---|---|---|
| Binary `COPY` | `SegmentStore.CopyAsync` (`SegmentStore.cs:23`) | Segments and both rollups are written with Npgsql's binary importer, not one `INSERT` per row. |
| One check per request | `IngestService.cs:86` | Run ownership is checked once per request, outside the COPY transaction. No per-row foreign key. |
| Atomic counter update | `RunStore.RecordIngestAsync` (`RunStore.cs:29`) | `row_count = row_count + n` at the end of the transaction, without locking the run first, so concurrent requests of one run do not wait for each other. |
| Capped writers | `SegmentCatalog.Writers` (`SegmentCatalog.cs:29`) | At most `Ingest:Writers` (4) COPYs at once; more requests wait. The comment records that four sessions used only 2.3 to 2.5 cores, so more mostly add contention. |
| Cached source keys | `SegmentCatalog.KeysAsync` (`SegmentCatalog.cs:45`) | A process-wide dictionary. Only new sources hit the database, in one `INSERT ... SELECT unnest(...)` and one `SELECT`. |
| Cached partitions | `SegmentCatalog.EnsureDaysAsync` (`SegmentCatalog.cs:107`) | Known days are in memory. A missing day creates its whole month, because creating a partition waits for the COPYs in flight; it should happen rarely. An advisory lock serializes this across fbmcp-c instances. |
| Ids in one round trip | `SegmentStore.NextIdsAsync` (`SegmentStore.cs:12`) | `nextval` for every segment of the request in one query; the sequence caches 100 values. |
| De-duplication in the transaction | `ClaimRequestAsync` (`IngestService.cs:318`) | `INSERT ... ON CONFLICT DO NOTHING` on (`run_id`, `kind`, `request`) is the first statement. A retry stops there. |
| No JSON tree | `IngestRowsAsync` (`IngestService.cs:67`) | `/ingest/rows` reads the body with `JsonDocument`/`JsonElement`, not a `JsonNode` tree. |
| Segment bodies read once | `IngestEndpoints.Segments` (`IngestEndpoints.cs:52`) | The body is copied into one buffer sized from `Content-Length` and parsed in place as a span. |
| Compressed bodies | `Program.cs:47` | Request decompression accepts gzip bodies (tested in `RunsAndIngestTests.cs:318`). |
| Append-only, analyzed daily | `PartitionService.AnalyzeAsync` (`PartitionService.cs:21`) | Segments and rollups are only inserted, so there is nothing to vacuum during a load; statistics are refreshed once per maintenance pass. |

## Memory

- A segment request lives in memory once: the body buffer, plus one `SegmentMeta` per segment holding a copy of its compressed bytes (`Segment.cs:238`). The 32 MB body limit bounds it.
- JSON rows are parsed from the `JsonDocument` once, then encoded one segment at a time; each `SegmentBuilder` is sized for one segment of up to 1,000 rows (`IngestService.cs:149`).

## On the agent side

fbmcp-w caps requests in flight per process (`FBMCP_SEGMENT_WINDOW`, default 16) and sends up to 16 segments per request, flushing after 250 ms (`fbmcp-w/src/Fbmcp.Pipeline/Segments/SegmentSender.cs:42`). A retry reuses the request number, which fbmcp-c de-duplicates.
