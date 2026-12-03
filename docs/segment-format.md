# Segment format

Matched rows are stored as **segments**. A segment holds up to 1,000 rows of one run, one source (terminal, archive, inner archive, file) and one UTC day, as compressed columns in one row of `row_segments`. fbmcp-w encodes segments itself and fbmcp-c stores them without decompressing. Rows that arrive as JSON on `/ingest/rows` are turned into the same segments by fbmcp-c (`src/Fbmcp.Api.Core/Ingest/IngestService.cs:123`).

The code is `src/Fbmcp.Api.Core/Segments/Segment.cs` (format and request), `SegmentBuilder.cs` (encoder) and `SegmentData.cs` (decoder). fbmcp-w has its own encoder (`fbmcp-w/src/Fbmcp.Pipeline/Segments/SegmentEncoder.cs`); no code is shared.

Encoding words: little-endian; **varint** is unsigned LEB128; **zig** is a zigzag varint (signed); **str** is a varint length and UTF-8 bytes.

## Request (`POST /ingest/segments`)

Content type `application/vnd.fbmcp.segments`.

| Part | Encoding |
|---|---|
| magic | `FBS1` |
| header | u32 length, then JSON: `request`, `run_id`, `instance`, `cycle_id`, `backup_dir`, `workflow`, `revision`, `config_hash` |
| segments | u32 count (1 to 4096), then each segment |
| crc | u32 CRC-32C of every byte before it |

A request is refused (400) when the magic, the CRC, the header or any length is wrong (`Segment.cs:269`).

## Segment

| Part | Encoding |
|---|---|
| meta | u32 length, then the metadata below (uncompressed) |
| raw length | u32: size of the columns before compression (at most 64 MB) |
| data | u32 length, then the columns compressed with zstd |

The metadata is not compressed, so fbmcp-c can index a segment without decoding it:

- str terminal, archive, inner archive, file.
- varint rows (1 to 1000), varint timed rows. When timed rows > 0: zig `ts_min`, zig `ts_max` (nanoseconds since 1970, both in one UTC day).
- varint attribute count (at most 256). Per attribute: str name, then `0` (open: more than 32 distinct values, or a JSON value) or `1` and the value set (varint count; per value `0` for missing, or `1` and str).
- varint count of minutes; per minute: zig minute number, varint rows.
- varint count of numeric entries; per entry: varint attribute, zig minute, varint count, f64 min, max, sum, zig first ts, varint first position, f64 first, zig last ts, varint last position, f64 last.

## Columns (inside `data`)

In this order:

1. varint n.
2. A bitmap of which rows have a time (bit i of byte i/8).
3. For each timed row: zig of its time minus the previous timed row's time.
4. For each row: zig of its line number minus the previous line number.
5. n flag bytes.
6. n varint raw lengths, then the raw lines back to back.
7. Per attribute, per row: varint tag, then
   - `0` missing,
   - `1` varint offset and varint length inside the row's raw line (a "slice"),
   - `2` str text,
   - `3` str JSON.

The slice tag is why attributes are cheap: an attribute whose text appears in the raw line (`level`, `msg`) costs two small varints instead of a copy (`SegmentBuilder.cs:80`).

## Row ids

A row's id is `seg_id × 1024 + position` (`SegmentFormat.IdShift = 10`, `Segment.cs:20`). The id finds the segment by primary key and the row inside it, so `GET /api/v1/rows/{id}` decodes one segment.

## Value sets and tags

For each attribute with at most 32 distinct text values, the segment lists them. fbmcp-c stores them as `tags`: `attr` + U+001F + value, or `attr` + U+001E for a missing value (`Segment.cs:128`). A GIN index on `tags` lets a filter such as `{"level":"ERROR"}` skip every segment whose set lacks `ERROR`. Attributes with too many values are listed in `open_attrs` and never skip a segment.

## Rollups written with each segment

The per-minute counts and numeric entries in the metadata become rows of `row_rollup_1m` and `row_rollup_num_1m` in the same transaction (`SegmentStore.cs:63`). Charts read these instead of rows. See [performance/chart-rollups.md](performance/chart-rollups.md).

A number is any text that matches optional spaces, optional minus, digits, optional decimals and exponent (`SegmentFormat.TryNumber`, `Segment.cs:49`).

See [features/ingest.md](features/ingest.md) for how requests are accepted and [performance/segment-storage.md](performance/segment-storage.md) for why rows are stored this way.
