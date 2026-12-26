# Rows stored as compressed segments

Blocks of up to 1,000 rows are stored as compressed columns in one database row, instead of one database row per log row.

## Why

Log lines of one file repeat a lot, so a block of them gives the compressor something to find; one line alone does not. Storing a block also pays index entries and per-row overhead once per segment.

## The design

- **One row per segment.** A segment is up to 1,000 rows of one run, one source and one UTC day. Index entries and per-row overhead are paid once per segment.
- **Columns, not rows.** Times and line numbers are delta-encoded as zigzag varints, so sorted values become one- or two-byte numbers. Raw lines are stored back to back after their lengths.
- **One section per column.** Each column is compressed on its own, so a read decompresses only the columns it needs. Columns of few distinct values are dictionary-encoded, and numeric ones are stored as float64 with their range in the header, so a range filter can skip a segment without decompressing it.
- **zstd level 1.** Fast compression through the system's `libzstd`.
- **The agent compresses.** The agent builds and compresses segments on its own machine. fbmcp-c stores them without decompressing; it only parses the small uncompressed metadata. Only rows that arrive as JSON are compressed in fbmcp-c.
- **No double compression.** `data` is `STORAGE EXTERNAL`, so PostgreSQL does not compress it again.
- **Byte comparisons.** Every text key is `COLLATE "C"`: identifiers need no linguistic order.
- **Small source keys.** The four source strings live once in `sources`; segments and rollups carry a 4-byte `source_key`.
- **Month partitions.** `row_segments` is partitioned by the month of the event day. A time filter prunes partitions, and retention drops a month with one `DROP TABLE`. PostgreSQL keeps memory and locks for every partition, so fifty years of history is 600 tables, not 18,000.

## The cost on reads

A segment must be decompressed to read its rows. Reads avoid that where they can: metadata answers counts, rollups answer charts, and value-set tags skip segments that cannot match. See [chart-rollups.md](chart-rollups.md) and [row-search.md](row-search.md).
