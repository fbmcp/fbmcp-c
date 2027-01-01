# Reports, Report Documents, and Automatic Reports

`fbmcp-c` provides three report capabilities: on-demand analytical reports, user-authored report documents with export and channel delivery, and scheduled automatic reports with optional AI summaries from `fbmcp-assist`.

## On-Demand Analytical Reports

Implemented in `src/Fbmcp.Api.Core/Reports/` (`ReportService`, `ReportQueries`, `ReportMath`, `ReportModel`) and mapped in `DataEndpoints.cs`:

- `GET /api/v1/reports` (`data.read`): computes period-over-period comparisons, baseline ratios, category/rule breakdowns, and summary statistics for the requested workflows and time range.

## Report Documents

Implemented in `src/Fbmcp.Api.Core/ReportDocuments/` (`ReportDocumentService`, `ReportDocumentExporter`) and `src/Fbmcp.Api/Operator/ReportDocumentEndpoints.cs`:

- Stored in `report_documents` (`id`, `owner_id`, `owner_name`, `visibility`, `title`, `preset`, `range`, `blocks` jsonb, `status`, `version` concurrency token, plus automatic-report fields `cadence`, `workspace`, `from`, `ai_state`, `ai_note`).
- Supports exporting report documents (`ReportDocumentExporter`) and delivering report summaries to configured notification channels (`NotificationDispatcher.SendReportAsync`).

| Method | Path | Permission | Description |
| --- | --- | --- | --- |
| `GET` | `/api/v1/report-documents` | `own.manage` | Lists report documents visible to the signed-in user (own, shared with everyone, and automatic reports). |
| `POST` | `/api/v1/report-documents` | `own.manage` | Creates a new report document. |
| `GET` | `/api/v1/report-documents/{reportId}` | `own.manage` | Returns a report document and `ETag`. |
| `GET` | `/api/v1/report-documents/{reportId}/export` | `own.manage` | Exports a report document. |
| `POST` | `/api/v1/report-documents/{reportId}/deliver` | `operations.manage` | Delivers a report summary to one or more configured notification channels (Slack, Teams, Email, Webhook). |
| `PUT` | `/api/v1/report-documents/{reportId}` | `own.manage` | Updates a report document (`412` on version mismatch). |
| `DELETE` | `/api/v1/report-documents/{reportId}` | `own.manage` | Deletes a report document (owner only, `403` otherwise). |

## Automatic Scheduled Reports

Implemented in `src/Fbmcp.Api.Core/AutoReports/` (`AutoReportService`, `AutoReportRunner`, `ReportBuilder`, `ReportCalendar`, `ReportRecipe`, `ReportSummaryClient`, `ReportWords`, `ReportWorkspaces`, `LicensedScope`), `src/Fbmcp.Api/Operator/ReportScheduleEndpoints.cs`, and `AutoReportJob`:

- Schedules are stored in `report_schedules (preset, workspace, cadence)`.
- Recipes are embedded JSON resources (`AutoReports/Recipes/monitoring.json`).
- A unique partial index on `report_documents (preset, workspace, cadence, from) WHERE cadence IS NOT NULL` guarantees at most one automatic report per workspace, cadence, and period across multiple `fbmcp-c` instances.
- **AI summaries**: when `Assist:BaseUrl` is configured, `ReportSummaryClient` posts the report's text facts to `POST {Assist:BaseUrl}/internal/v1/report-summary` with the certificate of `fbmcp-c`. No raw log rows or user tokens are sent. Failures never block report creation; `ai_state` records the outcome (`added`, `off`, `failed`, etc.) and `ai_note` records any diagnostic note.

| Method | Path | Permission | Description |
| --- | --- | --- | --- |
| `GET` | `/api/v1/report-schedules` | `data.read` | Lists automatic report schedules and effective configuration. |
| `PUT` | `/api/v1/report-schedules` | `reports.schedule` | Enables, disables, or updates a report schedule. |
| `POST` | `/api/v1/report-schedules/produce` | `operations.manage` | Triggers immediate manual generation of a scheduled report. |

## Configuration

- `AutoReports:Enabled` (default `true`), `IntervalSeconds` (default `300`), `GraceHours` (default `12`), `MaxWaitHours` (default `6`), `Keep` (default `52`, `0` keeps all).
- `Assist:BaseUrl`, `Assist:TimeoutSeconds` (default `180`).

With `Access:SeparateUsers=true` only the owner finds a report document; automatic reports stay readable by every user ([separate-users.md](./separate-users.md)).
