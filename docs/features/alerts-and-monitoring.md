# Server-Side Alerting, Notifications, Change Events, and Monitoring Status

`fbmcp-c` runs a server-side alerting engine, dispatches multi-channel notifications, integrates with `fbmcp-crud-monitoring` for automatic incidents, records deployment/change events, and exposes canonical workspace monitoring status and Prometheus metrics.

## Alert Evaluator and State Machine

Implemented in `src/Fbmcp.Api.Core/Alerts/` (`AlertEvaluator`, `AlertStateMachine`, `AlertService`), `AlertEvaluatorJob`, and `src/Fbmcp.Api/Operator/AlertEndpoints.cs`:

- `AlertEvaluatorJob` runs every `Alerts:IntervalSeconds` (default `60s`, disabled when `Alerts:Enabled=false`). With `Monitoring:Enabled=false` it is not registered and none of these calls exist ([separate-users.md](./separate-users.md)). Each round first checks the `fbmcp-c` and `daph` licenses (`LicensedScope`; `fbmcp-c` alone in headless mode) and evaluates nothing, with a warning in the log, when one is not usable. It also stops before reading any rows when no workflow has the `monitoring` preset.
- Each candidate signal is fingerprinted as `SHA256(workspace|workflowId|signalKey|entity)` and stored in `alert_instances` (unique index on `fingerprint`) with check constraints:
  - `state IN ('pending', 'firing', 'acknowledged', 'resolved')`
  - `severity IN ('critical', 'warning', 'info')`
- **Transitions**: a breach enters `pending` until `Alerts:DefaultForDurationSeconds` (default `120s`) elapses, then transitions to `firing`. Clearing a condition resolves after `Alerts:DefaultRecoverySeconds` (default `120s`). Every transition is recorded in `alert_transitions`.
- **Silences**: `alert_silences` match on workspace, `workflowIds`, `entities`, `ruleNames`, and `severities` within `[starts_at, ends_at]`. Silenced alerts suppress notifications and auto-incident creation.

## Notifications and Auto-Incidents

- **Channels (`notification_channels`)**: supports `slack`, `teams`, `pagerduty`, `opsgenie`, `email` (SMTP), and HMAC-signed `webhook`. Channel secrets are encrypted at rest using ASP.NET DataProtection (`fbmcp-c.alerts.channel-secret.v1`, keys persisted to `Alerts:KeysDir` when set) and exposed only as masked 4-character `secret_hint` values.
- **Routes (`notification_routes`)**: ordered routing rules matching `workspace`, `workflowIds`, and `severities` to target `channelIds`. Delivery attempts and latency/errors are logged in `notification_deliveries`.
- **Deep-links**: `Alerts:AlertLinkTemplate` (placeholders `{workspace}`, `{alertId}`, `{workflowId}`, `{entity}`) takes precedence over `Alerts:PortalBaseUrl`. When both are empty (headless mode), links are omitted.
- **Auto-incidents (`AutoIncidentClient`)**: when `Alerts:IncidentsBaseUrl` is set, firing alerts call `POST /internal/v1/incidents` with the certificate of `fbmcp-c` on `fbmcp-crud-monitoring` with `alertFingerprint` and evidence, and resolved alerts call `PATCH /internal/v1/incidents/{id}` (`status: "resolved"`) plus `POST /internal/v1/incidents/{id}/comments`.

## Alert, Silence, and Notification Endpoints

| Method | Path | Permission | Description |
| --- | --- | --- | --- |
| `GET` | `/api/v1/alerts` | `operations.read` | Lists alert instances with filtering. |
| `GET` | `/api/v1/alerts/summary` | `operations.read` | Returns alert counts by state and severity. |
| `GET` | `/api/v1/alerts/{id}` | `operations.read` | Returns one alert instance, its transition history, and delivery logs. |
| `POST` | `/api/v1/alerts/{id}/acknowledge` | `operations.manage` | Acknowledges a firing alert. |
| `POST` | `/api/v1/alerts/{id}/resolve` | `operations.manage` | Manually resolves an alert. |
| `GET` | `/api/v1/silences` | `operations.read` | Lists active and historical silences. |
| `POST` | `/api/v1/silences` | `operations.manage` | Creates a new silence window. |
| `DELETE` | `/api/v1/silences/{id}` | `operations.manage` | Deletes/expires a silence. |
| `GET` | `/api/v1/notifications/channels` | `alerting.manage` | Lists notification channels (with masked secret hints). |
| `POST` | `/api/v1/notifications/channels` | `alerting.manage` | Creates a notification channel. |
| `PUT` | `/api/v1/notifications/channels/{id}` | `alerting.manage` | Updates a notification channel. |
| `DELETE` | `/api/v1/notifications/channels/{id}` | `alerting.manage` | Deletes a notification channel. |
| `POST` | `/api/v1/notifications/channels/{id}/test` | `alerting.manage` | Sends a synthetic test notification to verify delivery. |
| `GET` | `/api/v1/notifications/routes` | `alerting.manage` | Lists notification routing rules. |
| `PUT` | `/api/v1/notifications/routes` | `alerting.manage` | Replaces notification routing rules. |

## Change Events

Mapped in `src/Fbmcp.Api/Operator/ChangeEventEndpoints.cs` and stored in `change_events`:

| Method | Path | Permission | Description |
| --- | --- | --- | --- |
| `GET` | `/api/v1/events/changes` | `operations.read` | Lists deployment, config, or operational change events by workspace and time range. |
| `POST` | `/api/v1/events/changes` | `operations.manage` | Records a change event (`workspace`, `kind`, `title`, `version`, `actor`, `url`, `workflowIds`, `entity`, `metadata`). |
| `DELETE` | `/api/v1/events/changes/{id}` | `operations.manage` | Deletes a change event. |

## Canonical Monitoring Status and Prometheus Metrics

Implemented in `MonitoringStatusService` and `src/Fbmcp.Api/Operator/MonitoringStatusEndpoints.cs`:

| Method | Path | Permission | Description |
| --- | --- | --- | --- |
| `GET` | `/api/v1/monitoring/status` | `operations.read` | Returns canonical health verdict, KPIs, attention items, and entity health states for all monitoring workspaces. |
| `GET` | `/api/v1/monitoring/{workspace}/status` | `operations.read` | Returns canonical monitoring status for one workspace. |
| `GET` | `/api/v1/monitoring/metrics` | `operations.read` | Exports monitoring KPIs and active alert gauges in Prometheus text exposition format. |
