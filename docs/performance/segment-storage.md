# Rows stored as compressed segments

**Tactic:** store blocks of up to 1,000 rows as compressed columns in one database row, instead of one database row per log row.

## Why

The first design had one `report_rows` row per log row, with a foreign key and five indexes (`src/Fbmcp.Api.Data/Migrations/InitialSql.cs:10`). Each stored row paid for a heap tuple, a foreign-key lookup, five index entries, WAL for all of them, and locale-aware text comparisons. The code comments record two of those costs as measured: locale-aware comparisons at 2.1 µs per row (`src/Fbmcp.Api.Data/Migrations/SegmentsSql.cs:8`) and the foreign key at 6.1 µs per row (`src/Fbmcp.Api.Core/Maintenance/RetentionService.cs:34`). The `Segments` migration drops that table (`20261202140320_Segments.cs:17`).

Log lines of one file repeat a lot. A block of them gives the compressor something to find; one line alone does not.

## What the code does

- **One row per segment.** A segment is up to 1,000 rows of one run, one source and one UTC day (`src/Fbmcp.Api.Core/Segments/Segment.cs:17`). Index entries and per-row overhead are paid once per segment.
- **Columns, not rows.** Times and line numbers are delta-encoded as zigzag varints, so sorted values become one- or two-byte numbers. Raw lines are stored back to back after their lengths (`SegmentBuilder.cs:123`).
- **Attributes as slices.** When an attribute's text appears in the raw line, only its offset and length are stored (`SegmentBuilder.cs:80`). `level=ERROR` in a line that contains `ERROR` costs two small varints.
- **zstd level 1.** Fast compression through the system's `libzstd`, called directly with `LibraryImport` (`src/Fbmcp.Api.Core/Segments/Zstd.cs:30`).
- **The agent compresses.** fbmcp-w builds and compresses segments on its own machine. fbmcp-c stores them without decompressing; it only parses the small uncompressed metadata (`Segment.cs:197`). Only rows that arrive as JSON are compressed in fbmcp-c.
- **No double compression.** `data` is `STORAGE EXTERNAL`, so PostgreSQL does not try to compress it again (`SegmentsSql.cs:53`).
- **Byte comparisons.** Every text key is `COLLATE "C"`: identifiers need no linguistic order.
- **Small source keys.** The four source strings live once in `sources`; segments and rollups carry a 4-byte `source_key`.
- **Day partitions.** `row_segments` is partitioned by event day. A time filter prunes partitions, and retention drops a day with one `DROP TABLE`.

## The cost on reads

A segment must be decompressed to read its rows. Reads avoid that where they can: metadata answers counts, rollups answer charts, and value-set tags skip segments that cannot match. See [chart-rollups.md](chart-rollups.md) and [row-search.md](row-search.md).
