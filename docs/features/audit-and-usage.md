# Audit Trail, Portal Activity, and Usage Analytics

`fbmcp-c` verifies and stores hash-chained agent audit trails, maintains an append-only log of operator actions, and records portal usage telemetry.

## Agent Audit Chains

Implemented in `src/Fbmcp.Api.Core/Audit/AuditChainService.cs` and `src/Fbmcp.Api/Operator/AdminEndpoints.cs`:

- Agents push batches of sequenced audit entries via `POST /audit/batches`.
- Entries are stored in `audit_entries (agent_id, seq)` with `hash` (64-char hex), `prev_hash`, `type`, `run_id`, `actor`, `time`, and `received_at`.
- Per-agent chain head and verification status are tracked in `audit_chains (agent_id, last_hash, ...)`.
- `InitialSql.AppendOnly` attaches a PostgreSQL `BEFORE UPDATE OR DELETE` trigger (`tr_audit_entries_append_only`) to `audit_entries` that blocks all updates and blocks deletes unless `fbmcpc.retention = 'on'` is set inside `RetentionService`.

| Method | Path | Permission | Description |
| --- | --- | --- | --- |
| `GET` | `/api/v1/audit/chains` | `audit.read` | Lists audit chain status for all agents (last sequence, last hash, break status). |
| `GET` | `/api/v1/audit/{agentId}/entries` | `audit.read` | Lists stored audit entries for an agent filtered by type, run, or time. |
| `POST` | `/api/v1/audit/{agentId}/resolve` | `audit.read` | Resolves a flagged audit chain discrepancy for an agent (recorded in `portal_actions`). |

## Portal Activity Log

Implemented in `src/Fbmcp.Api.Core/Portal/PortalActionLog.cs`:

- Records mutating operator/admin actions (workflow config changes, agent/credential changes, license updates, audit chain resolutions, settings changes) into `portal_actions` (`user_id`, `user_name`, `action`, `target_type`, `target_id`, `data` jsonb, `time`).
- Protected by the same append-only PostgreSQL trigger (`tr_portal_actions_append_only`). When a user deletes their account, the row stays and shows `deleted` instead of them ([own-data-and-deletion.md](./own-data-and-deletion.md)).
- Retained for `Retention:PortalActionsDays` (default `365` days).
- Every row is sealed (`ActionSeal`): `seal` is an HMAC-SHA-256 over the number of the row (`seq`), its time, action, target, the seal of the row before (`previous`) and two salted fingerprints, one of the user (`who_hash`) and one of the details (`data_hash`). The key is `Activity:SealKey`, 32 characters or more, and is not in the database. The service does not start without it. With another key every row counts as changed.
- `portal_action_chain` holds one row: the newest number and seal, and up to which number old rows were deleted, with a seal of its own. Whoever adds a row locks it first, so the rows follow one another.
- When a user deletes their account, the trigger removes the salt together with the name. The seal still fits, and the name cannot be found by trying names on the fingerprint.
- `GET /api/v1/activity/check` (`audit.read`) reads every row and answers `ok`, or the first number that is not as it was written (`problemAt`) and why (`problem`): a changed, missing, added or unsealed row. The maintenance job does the same at start and every `Retention:IntervalHours`, and writes `The record of actions was changed` at level Critical.
- Somebody who can write to the database can restore an older state of both tables. That shows only when the newest number (`last`) is also kept somewhere else, where it must never fall.
- Read via `GET /api/v1/activity` (`audit.read`).

## Portal Usage Analytics

Implemented in `src/Fbmcp.Api.Core/Portal/UsageService.cs` and `src/Fbmcp.Api/Operator/UsageEndpoints.cs`:

- Stores browser-reported active page time and named UI actions in `usage_events` (`user_id`, `user_name`, `session_id`, `kind`, `page`, `section`, `name`, `target`, `time`).
- Retained for `Retention:UsageDays` (default `365` days).

| Method | Path | Permission | Description |
| --- | --- | --- | --- |
| `POST` | `/api/v1/usage` | `own.manage` | Records a batch of portal usage events for the signed-in user. |
| `GET` | `/api/v1/usage` | `usage.read` | Returns aggregated portal usage metrics across users, pages, and actions. |
