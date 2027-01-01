# Detection Settings and Retention

`fbmcp-c` provides portal-wide detection thresholds, global and per-workflow data retention policies, and automated monthly partition maintenance.

## Detection Settings

Implemented in `src/Fbmcp.Api.Core/Settings/DetectionSettingsService.cs` and `src/Fbmcp.Api/Operator/DetectionSettingsEndpoints.cs`:

- Stored as a singleton row in `detection_settings` (`values` jsonb, `updated_by`, `version` concurrency token).
- Controls the portal-wide baseline and attention thresholds used by `OverviewQueries`, `MonitoringStatusService`, `AlertEvaluator`, and `ReportService` (individual workflows can override thresholds via `PUT /api/v1/workflows/{workflowId}/thresholds`).

| Method | Path | Permission | Description |
| --- | --- | --- | --- |
| `GET` | `/api/v1/settings/detection` | `data.read` | Returns effective detection thresholds and `ETag`. |
| `PUT` | `/api/v1/settings/detection` | `detection.manage` | Updates portal-wide detection thresholds (`412` on `If-Match` mismatch). |

## Retention and Partition Maintenance

Implemented in `src/Fbmcp.Api.Core/Maintenance/` (`RetentionService`, `PartitionService`), `MaintenanceJob`, and `HygieneEndpoints.cs`:

- `MaintenanceJob` runs at startup and every `Retention:IntervalHours` (default `24h`). It runs `PartitionService.AnalyzeAsync` followed by `RetentionService.RunAsync`.
- **Global retention settings** (`0` keeps forever):
  - `Retention:RunEventsDays` (default `90`): deletes old `run_events` in batches of `5,000`.
  - `Retention:RunResultsDays` (default `0`): deletes finished non-claimed runs and their `row_segments`, `row_rollup_1m`, `row_rollup_num_1m`, and `rule_rollup_1m` rows (preserving non-dropped dedupe runs).
  - `Retention:SummariesDays` (default `0`): deletes old rows from `run_summaries`, `run_categories`, `run_measures`, `run_subject_dims`, and `run_rule_summaries`.
  - `Retention:ReportRowsDays` (default `0`): drops monthly `row_segments` partitions older than the cutoff via `PartitionService.DropBeforeAsync` and trims `row_history` / `row_keys` (keeping untimed `1970-01-01` rows).
  - `Retention:UsageDays` (default `365`): deletes old `usage_events`.
  - `Retention:PortalActionsDays` (default `365`): deletes old `portal_actions` the same way as `audit_entries`.
  - `Retention:AssistantDays` (default `365`): deletes old `assistant_usage` and `assistant_feedback`.
  - `Retention:AuditDays` (default `0`): deletes old `audit_entries` inside a transaction setting `fbmcpc.retention = 'on'` to satisfy the append-only trigger.
- **Per-workflow retention overrides (`workflow_retention_policies`)**: an admin sets how many days the run results of one `workflowId` are kept, shorter than `Retention:RunResultsDays`. Runs of workflows that remove duplicate rows stay, like with the global setting. The other periods are global only.

| Method | Path | Permission | Description |
| --- | --- | --- | --- |
| `GET` | `/api/v1/settings/retention` | `hygiene.manage` | Lists global retention defaults and per-workflow overrides. |
| `PUT` | `/api/v1/settings/retention/{workflowId}` | `hygiene.manage` | Creates or updates a per-workflow retention override. |
| `DELETE` | `/api/v1/settings/retention/{workflowId}` | `hygiene.manage` | Removes a per-workflow retention override. |
