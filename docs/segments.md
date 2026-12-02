# Segments

Rows are stored as segments: up to 1,000 rows of one run, one source (terminal, archive, inner archive, file)
and one UTC day, as compressed columns in one Postgres row of `row_segments`. The agent encodes them straight
from fbmp's batches and fbmcp-c stores them without decompressing. Rows sent as JSON to `/ingest/rows` are
turned into the same segments by fbmcp-c.

Why: one row of `report_rows` cost 1,297 B of storage, 1,672 B of WAL and about 69 µs of Postgres CPU (a
foreign-key lookup, five index inserts, locale-aware comparisons). A segment costs about 17 B and 0.1 µs per
row, because log lines repeat and only a block of them gives the compressor something to find.

## Request: `POST /ingest/segments`

Content type `application/vnd.fbmcp.segments`. Little-endian; "varint" is unsigned LEB128, "zig" a zigzag varint,
"str" a varint length followed by UTF-8 bytes.

| Part | Encoding |
|---|---|
| magic | `FBS1` |
| header | u32 length, then JSON: `request`, `run_id`, `instance`, `cycle_id`, `backup_dir`, `workflow`, `revision`, `config_hash` |
| segments | u32 count (1–4096), then each segment |
| crc | u32 CRC-32C of every byte before it |

`(run_id, "segments", request)` is recorded in `ingest_requests`: a repeated request changes nothing.

## Segment

| Part | Encoding |
|---|---|
| meta | u32 length, then the metadata below |
| raw length | u32: bytes of the columns before compression |
| data | u32 length, then the columns compressed with zstd |

Metadata, uncompressed so fbmcp-c can store a segment without decoding it:

- str terminal, archive, inner archive, file;
- varint rows (1–1000), varint timed rows; if timed rows > 0, zig ts_min and ts_max (ns since 1970, one UTC day);
- varint attribute count; per attribute: str name, then 0 (open: more than 32 distinct values, or JSON values)
  or 1 followed by the value set (varint count; per value 0 for missing, or 1 and str);
- varint count of minutes; per minute: zig minute number, varint rows;
- varint count of numeric entries; per entry: varint attribute, zig minute, varint count, f64 min, max, sum,
  zig first ts, varint first position, f64 first, zig last ts, varint last position, f64 last.

Columns, in this order:

- varint n;
- a bitmap of which rows have a time (bit i of byte i/8);
- for each row with a time, zig of its time minus the previous such time;
- for each row, zig of its line minus the previous line;
- n flag bytes;
- n varint raw lengths, then the raw lines;
- per attribute, per row: varint tag, then 0 nothing (missing), 1 varint offset and length inside the raw line,
  2 str text, 3 str JSON.

A row's id is `seg_id × 1024 + position`.

## Reads

- **Rows page.** Candidate segments are picked by run, workflow, source, time and the value sets (a filter
  `{"level":"12"}` skips every segment whose set lacks it). They are decoded newest first until the page is
  certain. Totals come from segment counts; with a text or attribute filter they are counted up to 10,000.
- **Row drawer.** One segment, decoded.
- **Histogram and series.** Whole minutes come from `row_rollup_1m` and `row_rollup_num_1m`; partial minutes at
  the edges, buckets under a minute, and text or attribute filters decode segments. Answers carry an ETag that
  changes when rows are stored.

## Storage

`row_segments` is partitioned by event day. Ingest creates a missing day's whole month of partitions at once,
since creating a partition waits for the COPYs in flight. Retention drops whole days. Text keys are
`COLLATE "C"`, and `data` is `STORAGE EXTERNAL` so Postgres does not try to compress it again.
