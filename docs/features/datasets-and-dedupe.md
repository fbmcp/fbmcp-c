# Datasets and Deduplication

Workflows that repeatedly snapshot or incrementally re-read records can enable deduplication so current totals count only the latest version of each entity key while preserving replaced versions for historical as-of queries.

## Storage Schema (`DedupeSql`)

- `runs.dedupe`: tracks a dedupe run's processing state (`DedupeStates`, null while running, then pending/done/dropped).
- `row_keys (workflow, key, event_day, run_id)`: tracks the UTC day partitions and run ID holding the current active version of each deduplicated key (`COLLATE "C"`).
- `row_history`: stores superseded rows moved out of `row_segments`, retaining `run_id`, `workflow`, `source_key`, `rule`, `replaced_by`, `replaced_at`, `row_count`, `attrs`, `raw_length`, and compressed `data bytea` (`STORAGE EXTERNAL`).

## Deduplication Pipeline

Implemented in `src/Fbmcp.Api.Core/Dedupe/` (`DedupeService`, `DedupeSpec`, `DedupeRuns`, `RowIdentity`, `StoredSegments`, `TotalsBuilder`, `TotalsWriter`, `RuleTotals`, `AsOfTotals`) and executed by `DedupeJob` (`src/Fbmcp.Api/Jobs/Jobs.cs`):

- `DedupeJob` polls every `Dedupe:IntervalSeconds` (default `5s`).
- `DedupeService.ProcessPendingAsync` processes completed runs of dedupe workflows in batches up to `Dedupe:MaxRows` (default `200,000` rows; a single larger run is never split and runs alone).
- Row identities are hashed with `XxHash128` (`System.IO.Hashing`, `RowIdentity.cs`) according to the workflow's `DedupeSpec`.
- Unchanged rows seen in earlier runs are dropped; replaced versions are moved to `row_history`; active `row_keys` are updated; and `TotalsBuilder` / `TotalsWriter` recompute `run_summaries`, `run_categories`, `run_measures`, `run_subject_dims`, and `run_rule_summaries` over the kept rows.
- `AsOfTotals` reads `row_segments` together with `row_history` (filtering by `replaced_at`) to answer `GET /api/v1/measures/asof` as of any historical timestamp.
- `RetentionService` preserves dedupe runs unless their `dedupe` state is `dropped`, and trims `row_history` and `row_keys` alongside `ReportRowsDays` (keeping untimed `1970-01-01` rows).

## Dataset Metadata

`src/Fbmcp.Api.Core/Configs/Datasets.cs`, `Presets.cs`, `TileFields.cs`, and `WorkflowViews.cs` extract dataset metadata (preset/vertical, subject field, dimensions, measures, and display formats) from workflow configs for use by `IngestService`, `SubjectJoin`, `DashboardService`, `MonitoringStatusService`, and `AutoReportService`.
