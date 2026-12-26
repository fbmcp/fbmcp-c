# Data Hygiene (Redaction), Detection Settings, and Retention

`fbmcp-c` provides configurable PII/secret redaction, portal-wide detection thresholds, global and per-workflow data retention policies, and automated monthly partition maintenance.

## Data Hygiene and PII Redaction

Implemented in `src/Fbmcp.Api.Core/Hygiene/RedactionService.cs` (`RedactionEngine`, `HygieneService`) and `src/Fbmcp.Api/Operator/HygieneEndpoints.cs`:

- Stored in `hygiene_settings` (`enabled`, `mode`, `detectors` jsonb, `custom_rules` jsonb, `updated_by`, optimistic `ETag` version `"h{Version}"`).
- **Built-in detectors**:
  - Enabled by default: `credit_card` (validated with Luhn checksum `IsValidLuhn`), `jwt`, `api_key`, `ssn`
  - Disabled by default: `email`, `ipv4`, `phone`
- **Custom rules**: user-defined regex patterns (`id`, `name`, `pattern`, optional `replacement`, `enabled`) executed with a `100ms` per-regex timeout (`RegexTimeout`).
- **Modes**: `mask` (replaces matches with `[REDACTED:<rule>]` or custom replacement) or `hash` (replaces matches with a deterministic hash token).

| Method | Path | Policy | Description |
| --- | --- | --- | --- |
| `GET` | `/api/v1/settings/hygiene` | `Operator` | Returns current hygiene/redaction settings and `ETag`. |
| `PUT` | `/api/v1/settings/hygiene` | `Operator` | Updates hygiene settings (`412` on `If-Match` mismatch). |
| `POST` | `/api/v1/settings/hygiene/test` | `Operator` | Runs `RedactionEngine.Scrub` on sample text and returns redacted output and per-rule match counts. |

## Detection Settings

Implemented in `src/Fbmcp.Api.Core/Settings/DetectionSettingsService.cs` and `src/Fbmcp.Api/Operator/DetectionSettingsEndpoints.cs`:

- Stored as a singleton row in `detection_settings` (`values` jsonb, `updated_by`, `version` concurrency token).
- Controls the portal-wide baseline and attention thresholds used by `OverviewQueries`, `MonitoringStatusService`, `AlertEvaluator`, and `ReportService` (individual workflows can override thresholds via `PUT /api/v1/workflows/{workflowId}/thresholds`).

| Method | Path | Policy | Description |
| --- | --- | --- | --- |
| `GET` | `/api/v1/settings/detection` | `Viewer` | Returns effective detection thresholds and `ETag`. |
| `PUT` | `/api/v1/settings/detection` | `Operator` | Updates portal-wide detection thresholds (`412` on `If-Match` mismatch). |

## Retention and Partition Maintenance

Implemented in `src/Fbmcp.Api.Core/Maintenance/` (`RetentionService`, `PartitionService`), `MaintenanceJob`, and `HygieneEndpoints.cs`:

- `MaintenanceJob` runs at startup and every `Retention:IntervalHours` (default `24h`). It runs `PartitionService.AnalyzeAsync` followed by `RetentionService.RunAsync`.
- **Global retention settings** (`0` keeps forever):
  - `Retention:RunEventsDays` (default `90`): deletes old `run_events` in batches of `5,000`.
  - `Retention:RunResultsDays` (default `0`): deletes finished non-claimed runs and their `row_segments`, `row_rollup_1m`, `row_rollup_num_1m`, and `rule_rollup_1m` rows (preserving non-dropped dedupe runs).
  - `Retention:SummariesDays` (default `0`): deletes old rows from `run_summaries`, `run_categories`, `run_measures`, `run_subject_dims`, and `run_rule_summaries`.
  - `Retention:ReportRowsDays` (default `0`): drops monthly `row_segments` partitions older than the cutoff via `PartitionService.DropBeforeAsync` and trims `row_history` / `row_keys` (keeping untimed `1970-01-01` rows).
  - `Retention:UsageDays` (default `365`): deletes old `usage_events`.
  - `Retention:AuditDays` (default `0`): deletes old `audit_entries` inside a transaction setting `fbmcpc.retention = 'on'` to satisfy the append-only trigger.
- **Per-workflow retention overrides (`workflow_retention_policies`)**: allows admins to set shorter retention windows per `workflowId`.

| Method | Path | Policy | Description |
| --- | --- | --- | --- |
| `GET` | `/api/v1/settings/retention` | `Operator` | Lists global retention defaults and per-workflow overrides. |
| `PUT` | `/api/v1/settings/retention/{workflowId}` | `Admin` | Creates or updates a per-workflow retention override. |
| `DELETE` | `/api/v1/settings/retention/{workflowId}` | `Admin` | Removes a per-workflow retention override. |
