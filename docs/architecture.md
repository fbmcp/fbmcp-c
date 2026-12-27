# `fbmcp-c` Internal Architecture

`fbmcp-c` is an ASP.NET Core (.NET 10) web service backed by PostgreSQL 17. It runs as a standard Linux/macOS process or as a Windows Service (`UseWindowsService(o => o.ServiceName = "fbmcp-c")`).

## Project Boundaries

The solution (`fbmcp-c.slnx`) separates runtime responsibilities across four projects in `src/`:

| Project | Role | Key Dependencies |
| --- | --- | --- |
| `Fbmcp.Api.Data` | EF Core `FbmcpDbContext`, entity models, PostgreSQL migrations, and raw SQL helpers (`InitialSql`, `SegmentsSql`, `MonthPartitionsSql`, `DedupeSql`, `RulesSql`). | `Npgsql.EntityFrameworkCore.PostgreSQL` |
| `Fbmcp.Api.Core` | Domain logic: ingest pipeline, FBS1/FC2 binary segment codec (`libzstd` via `AllowUnsafeBlocks`), analytical query engine, search/aggregations, dedupe, homes matching, alerting/notifications, auto-reports, tracing/topology/RCA, redaction, sandbox, portal file upload, licensing, and runtime integrity. | `Fbmcp.Api.Data`, `System.IO.Hashing`, `Fbmcp.Api.Integrity.Generators` (analyzer) |
| `Fbmcp.Api` | HTTP host (`Program.cs`), Minimal API endpoint groups (Agent, Ingest, Operator, Licenses, Health, OpenAPI), auth handlers, rate limiting, license enforcement middleware, and `BackgroundService` jobs. | `Fbmcp.Api.Core`, `Fbmcp.Auth.Client` (from `$(FbmcpARoot)`), `Microsoft.AspNetCore.OpenApi`, `Fbmcp.Api.Integrity.Generators` (analyzer) |
| `Fbmcp.Api.Integrity.Generators` | Roslyn incremental source generator (`IntegritySourceGenerator`) and analyzer (`LicenseIntegrityAnalyzer`) emitting masked public key vaults and build-epoch integrity checks into `Fbmcp.Api.Core` and `Fbmcp.Api`. | `Microsoft.CodeAnalysis.CSharp` |

## HTTP Pipeline and Middleware Order

`src/Fbmcp.Api/Program.cs` configures Kestrel with `MaxRequestBodySize = 32 MB` and `KeepAliveTimeout = 3 minutes` (to support 60-second agent long-polls, SSE streams, and compressed segment uploads).

When `Database:MigrateOnStartup` is `true`, EF Core runs `Database.MigrateAsync()` with an unlimited command timeout before accepting traffic.

Middleware executes in this exact order:

1. **Proxy headers (`ProxyHeaders.UseProxyHeaders`)** — Applies `X-Forwarded-For` and `X-Forwarded-Proto` (1 hop) only when `ForwardedHeaders:KnownProxies` is non-empty.
2. **Exception handler (`UseExceptionHandler`)** — Returns RFC 7807 `ProblemDetails`.
3. **Security event logger (`SecurityEvents.UseSecurityEvents`)** — Logs every `401`, `403`, and `429` response to the `Fbmcp.Security` category with method, path (without query string), user/agent ID, and client IP.
4. **Status code pages (`UseStatusCodePages`)**.
5. **Static portal files (optional)** — When `Portal:Path` is configured, serves built `daph` static files and maps SPA fallback to `index.html`.
6. **CORS (`UseCors`)** — Policy `portal` applies only to `/api/v1` using `Cors:Origins` and exposes `ETag`, `Location`, and `Content-Disposition`. Agent and ingest routes never enable CORS.
7. **Request decompression (`UseRequestDecompression`)**.
8. **Authentication & Authorization (`UseAuthentication`, `UseAuthorization`)**:
   - Portal callers authenticate via `AddFbmcpAuth` (`Fbmcp.Auth.Client`, validating JWTs through `fbmcp-a` for audience `fbmcp-c`) with policies `Viewer`, `Operator`, and `Admin`.
   - Agents authenticate via `AgentTokenHandler` (`Bearer` or `X-Api-Key`) with policy `agent` (requires `agent_id` claim and `agent_disabled != true`).
9. **Rate limiting (`UseRateLimiter`)** — Fixed-window per-user limiter on `/api/v1` (`RateLimit:ApiPerMinute`, default `600`, returns `429` with `Retry-After: 60`). Agent and ingest paths have no rate limit.
10. **License and runtime integrity enforcement (`UseLicenseEnforcement`)** — Checks `RuntimeSeal.IsHealthy` (`503` on failure), `EntitlementPolicy.RequireTier(Standard)` (`402` on failure), and `RequiresLicense` endpoint metadata (`403` for agent/ingest needing `fbmcp-c`; `402` for `/api/v1` needing `fbmcp-c` and `daph`, or `fbmcp-c` alone in headless mode). Endpoints marked `AllowUnlicensed` (`/api/v1/licenses/*`) bypass license checks.

Three OpenAPI documents are served at `/openapi/{documentName}.json` (requiring `Viewer`): `agent`, `ingest`, and `operator`. Health probes are mapped at `/health/live` (liveness) and `/health/ready` (checks `DatabaseHealthCheck` and `LicenseHealthCheck`).

## Database Architecture (PostgreSQL 17)

`FbmcpDbContext` maps all tables and columns to `snake_case`, enables the `pg_trgm` extension, and stores migrations history in `ef_migrations_history`.

### Core Relational Tables

- **Control plane & agents**: `workflows`, `workflow_revisions`, `agents`, `agent_credentials`, `work_items`, `source_cursors`
- **Runs & summaries**: `runs`, `run_events`, `run_summaries`, `run_categories`, `run_measures`, `run_subject_dims`, `run_rule_summaries`, `ingest_requests`
- **Audit & usage**: `audit_entries`, `audit_chains`, `portal_actions`, `usage_events`
- **Licensing**: `licenses`, `license_state`
- **Portal state**: `dashboards`, `dashboard_shares`, `workflow_groups`, `saved_filters`, `detection_settings`, `assistant_prompts`, `assistant_feedback`, `report_documents`, `report_schedules`
- **Homes matching**: `home_listings`, `home_pairs`, `home_markets`
- **Alerting, changes & hygiene**: `alert_instances`, `alert_transitions`, `alert_silences`, `notification_channels`, `notification_routes`, `notification_deliveries`, `change_events`, `hygiene_settings`, `workflow_retention_policies`
- **Tracing & topology**: `trace_spans`, `topology_edges`

### Segment Store, Partitioning, and Rollups

Raw log and rule rows are stored in compressed binary segments rather than one SQL row per log line (`SegmentsSql` and `MonthPartitionsSql`):

- `sources` — Deduplicated `(terminal, archive, inner_archive, file)` lookup table with `COLLATE "C"` byte comparison.
- `row_segments` — Range-partitioned by `event_day` (`DATE`) into monthly partitions (`row_segments_pyyyyMM`) plus `row_segments_p19700101` for untimed rows. Each segment holds up to 1,000 rows (`SegmentFormat.MaxRows`), uncompressed metadata (`ts_min`, `ts_max`, `attrs`, `tags` GIN index, `open_attrs`), and zstd-compressed column payload (`data bytea` with `STORAGE EXTERNAL`). Row IDs are computed as `(seg_id << 10) + position`.
- `row_rollup_1m`, `row_rollup_num_1m`, `rule_rollup_1m` — Append-only per-minute rollup tables for fast histograms, numeric time series, and rule duration charts without decompressing segments.
- `row_keys` and `row_history` — Support deduplicated workflows (`DedupeSql`), tracking each key's active version and archiving superseded versions for as-of queries.

### Append-Only Audit Triggers

`InitialSql.AppendOnly` installs `fbmcpc_append_only()` triggers on `audit_entries` and `portal_actions`. `UPDATE` is always rejected; `DELETE` is rejected unless the PostgreSQL transaction sets `fbmcpc.retention = 'on'` (used exclusively by `RetentionService`).

## Ingest Pipeline and Writer Pool

`IngestService` handles all `/ingest/*` endpoints:

- Binary segments (`/ingest/segments`, media type `application/vnd.fbmcp.segments`, magic `FBS1` / `FC2\0`) are validated and copied directly into `row_segments` via PostgreSQL `COPY` without decompressing the row payload.
- JSON row batches (`/ingest/rows`) are parsed with `JsonElement` and encoded into segments before storage.
- `SegmentCatalog` caches source keys and ensures monthly partitions exist before writing.
- Concurrent `COPY` transactions are bounded by `SegmentCatalog.Writers` (`SemaphoreSlim`, default `Ingest:Writers = 4`) to prevent PostgreSQL write contention.
- Request idempotency is enforced inside the transaction via `ingest_requests (run_id, kind, request)`.

## Background Jobs

`Program.cs` registers eight `BackgroundService` workers:

| Job | Schedule / Config | Responsibility |
| --- | --- | --- |
| `LeaseExpiryJob` | `Work:ExpiryCheckSeconds` (default `10s`) | Requeues expired claimed `work_items` or marks them `abandoned` when `attempts >= max_attempts`. |
| `MaintenanceJob` | `Retention:IntervalHours` (default `24h`) | Runs `ANALYZE` on segment tables (`PartitionService`) and enforces global and per-workflow retention (`RetentionService`). |
| `DedupeJob` | `Dedupe:IntervalSeconds` (default `5s`) | Processes finished runs of dedupe workflows (`DedupeService`), moving replaced rows to `row_history` and recomputing totals. |
| `HomesJob` | `Homes:IntervalSeconds` (default `60s`) | Matches cross-agency real-estate listings into homes (`HomeService`) using `fbmcp-ml` when configured. |
| `AlertEvaluatorJob` | `Alerts:IntervalSeconds` (default `60s`, gated by `Alerts:Enabled` and `Monitoring:Enabled`) | Evaluates monitoring workflows, rules, and agents; transitions alert states; dispatches notifications; manages auto-incidents. |
| `LicenseRefreshJob` | `License:RefreshSeconds` | Loads and verifies `fbmcp-c` and `daph` licenses on startup (before serving requests) and refreshes periodically. |
| `IntegrityHostedService` | Periodic background check | Continuously verifies runtime binary/key integrity (`RuntimeSeal`). |
| `AutoReportJob` | `AutoReports:IntervalSeconds` (default `300s`) | Generates scheduled periodic report documents and requests AI summaries from `fbmcp-assist`. |

## Startup Integrity and Post-Publish Hardening

- At compile time, `Fbmcp.Api.Integrity.Generators` embeds masked Ed25519 public keys and the build epoch (`FbmcpBuildEpoch`).
- At startup, `StartupIntegrityVerifier.VerifyOnStartup` checks the binary and optional portal files when `FbmcpIntegrityEnforce=true`.
- Release builds run `scripts/harden.mjs` (which strips `.pdb` files, invokes `tools/IlHardenTool`, and signs `integrity.json` with an Ed25519 key) and verify output with `scripts/verify-dist.mjs`.
