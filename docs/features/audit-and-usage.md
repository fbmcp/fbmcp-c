# Audit Trail, Portal Activity, and Usage Analytics

`fbmcp-c` verifies and stores hash-chained agent audit trails, maintains an append-only log of operator actions, and records portal usage telemetry.

## Agent Audit Chains

Implemented in `src/Fbmcp.Api.Core/Audit/AuditChainService.cs` and `src/Fbmcp.Api/Operator/AdminEndpoints.cs`:

- Agents push batches of sequenced audit entries via `POST /audit/batches`.
- Entries are stored in `audit_entries (agent_id, seq)` with `hash` (64-char hex), `prev_hash`, `type`, `run_id`, `actor`, `time`, and `received_at`.
- Per-agent chain head and verification status are tracked in `audit_chains (agent_id, last_hash, ...)`.
- `InitialSql.AppendOnly` attaches a PostgreSQL `BEFORE UPDATE OR DELETE` trigger (`tr_audit_entries_append_only`) to `audit_entries` that blocks all updates and blocks deletes unless `fbmcpc.retention = 'on'` is set inside `RetentionService`.

| Method | Path | Policy | Description |
| --- | --- | --- | --- |
| `GET` | `/api/v1/audit/chains` | `Viewer` | Lists audit chain status for all agents (last sequence, last hash, break status). |
| `GET` | `/api/v1/audit/{agentId}/entries` | `Viewer` | Lists stored audit entries for an agent filtered by type, run, or time. |
| `POST` | `/api/v1/audit/{agentId}/resolve` | `Admin` | Resolves a flagged audit chain discrepancy for an agent (recorded in `portal_actions`). |

## Portal Activity Log

Implemented in `src/Fbmcp.Api.Core/Portal/PortalActionLog.cs`:

- Records mutating operator/admin actions (workflow config changes, agent/credential changes, license updates, audit chain resolutions, settings changes) into `portal_actions` (`user_id`, `user_name`, `action`, `target_type`, `target_id`, `data` jsonb, `time`).
- Protected by the same append-only PostgreSQL trigger (`tr_portal_actions_append_only`).
- Read via `GET /api/v1/activity` (`Viewer`).

## Portal Usage Analytics

Implemented in `src/Fbmcp.Api.Core/Portal/UsageService.cs` and `src/Fbmcp.Api/Operator/UsageEndpoints.cs`:

- Stores browser-reported active page time and named UI actions in `usage_events` (`user_id`, `user_name`, `session_id`, `kind`, `page`, `section`, `name`, `target`, `time`).
- Retained for `Retention:UsageDays` (default `365` days).

| Method | Path | Policy | Description |
| --- | --- | --- | --- |
| `POST` | `/api/v1/usage` | `Viewer` | Records a batch of portal usage events for the signed-in user. |
| `GET` | `/api/v1/usage` | `Admin` | Returns aggregated portal usage metrics across users, pages, and actions. |
