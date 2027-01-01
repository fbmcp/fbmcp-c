# Ingest Pipeline and Portal File Upload

`fbmcp-c` ingests structured rows, compressed segments, summaries, categories, measures, rule summaries, and run completion records from `fbmcp-w` agents (`src/Fbmcp.Api/Ingest/IngestEndpoints.cs`, `src/Fbmcp.Api.Core/Ingest/IngestService.cs`). It also supports direct file/archive upload ingestion from the portal via an embedded `fbmcp-w` process (`src/Fbmcp.Api.Core/Ingest/PortalIngestService.cs`).

## Agent Ingest Endpoints (`/ingest/*`)

All `/ingest/*` endpoints belong to OpenAPI document `/openapi/ingest.json`, require the `agent` policy, require a usable `fbmcp-c` license (`403` when unusable), and check the `ingest.pipeline.enabled` entitlement. Requests up to `32 MB` are accepted by Kestrel.

| Method | Path | Content-Type | Description |
| --- | --- | --- | --- |
| `POST` | `/ingest/segments` | `application/vnd.fbmcp.segments` | Stores pre-compressed FBS1/FC2 binary segments directly via PostgreSQL `COPY` without decompressing row bodies. Supports both match segments (`rule = ""`) and rule segments (`rule != ""`). |
| `POST` | `/ingest/rows` | `application/json` | Accepts `{"request": n, "rows": [...]}` from `fbmdr`'s HTTP reporter, parses with `JsonElement`, encodes into segments, and stores them. |
| `POST` | `/ingest/summaries` | `application/json` | Stores grouped run summary counts and time bounds into `run_summaries`. |
| `POST` | `/ingest/categories` | `application/json` | Stores per-day category value counts into `run_categories`. |
| `POST` | `/ingest/measures` | `application/json` | Stores per-day, per-dimension numeric measure sketches into `run_measures`. |
| `POST` | `/ingest/rules` | `application/json` | Stores rule outcome counts and duration sketches into `run_rule_summaries`. |
| `POST` | `/ingest/runs` | `application/json` | Records run completion status, timestamps, and statistics for local or cycle runs. |

All ingest endpoints return `204 No Content` on both initial store and idempotent duplicate retry (`ingest_requests (run_id, kind, request)`), `400` on validation errors, and `403` if the run belongs to another agent or an unregistered workflow.

## Binary Segment Format (`FBS1` / `FC2`)

Defined in `src/Fbmcp.Api.Core/Segments/Segment.cs`:

- Each segment holds at most `1,000` rows (`SegmentFormat.MaxRows`) belonging to one run, one source (`terminal`, `archive`, `inner_archive`, `file`), and one UTC day (or `1970-01-01` for untimed rows).
- Row IDs are encoded as `(seg_id << 10) + position`.
- Segment metadata travels uncompressed: `ts_min`, `ts_max`, attribute names, closed value sets (up to `MaxValueSet = 32` distinct values stored in `tags` with `\u001f` / `\u001e` separators and indexed with GIN; higher-cardinality attributes are marked in `open_attrs`), per-minute row counts (`row_rollup_1m`), per-minute numeric stats (`row_rollup_num_1m`), and rule stats (`rule_rollup_1m`).
- Column payloads use `FC2\0` encoding (standard, dictionary-encoded strings up to `512` entries, float64, float64-with-text) compressed with `libzstd` (`Segments/Zstd.cs`) and stored in `row_segments.data` with `STORAGE EXTERNAL`.

## Writer Pool and Subject Extraction

- `SegmentCatalog` caches `sources` keys, ensures monthly partitions exist before `COPY`, and serializes concurrent `COPY` transactions through a `SemaphoreSlim` sized by `Ingest:Writers` (default `4`).
- For non-dedupe workflows with a configured dataset `subject.field`, `IngestService` extracts subject-dimension counts into `run_subject_dims` during ingest. For dedupe workflows, subject dimensions are computed by `DedupeJob` after deduplication.

## Portal File Upload Ingestion

Implemented in `PortalIngestService` and mapped in `WorkflowAndWorkEndpoints.cs`:

- `POST /api/v1/workflows/{workflowId}/ingest` (requires `operations.manage`): accepts multipart file/archive uploads (up to `PortalIngest:MaxUploadBytes`, default `512 MB`, and `PortalIngest:MaxFiles`, default `32`).
- `GET /api/v1/ingest/upload-status` (requires `data.read`): reports whether portal upload is enabled and configured.
- For each upload, `fbmcp-c` allocates an isolated per-run directory under `PortalIngest:TempDir` (or system temp), mints a temporary credential for the `portal-upload` system agent passed via `FBMCP_PORTAL_TOKEN`, spawns the bundled `fbmcp-w` binary (`PortalIngest:FbmcpWPath` or fallback `Sandbox:FbmcpWPath`) with a `PortalIngest:TimeoutSeconds` limit (default `600s`) and concurrency cap `PortalIngest:MaxConcurrent` (default `2`), and deletes the temp directory and credential on exit.
- An upload needs usable licenses (`LicensedScope`). It registers the workflow for `portal-upload`, and points every reporter that sends to an `/ingest/` address at `Service:LocalPort` with the upload's token. No alert is raised when this agent is silent.
- On startup, `PortalIngestService.Sweep()` removes any leftover run directories from a prior crash.
