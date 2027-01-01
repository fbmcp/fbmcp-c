# Workflows, Config Revisions, Source Cursors, and Groups

`fbmcp-c` is the central store for versioned workflow configurations, per-workflow overview thresholds, source read cursors, and per-user workflow groupings.

## Workflow Configurations and Revisions

Implemented in `src/Fbmcp.Api.Core/Configs/ConfigService.cs` and `src/Fbmcp.Api/Operator/WorkflowAndWorkEndpoints.cs`:

- Stored in `workflows` (metadata + optional `thresholds` jsonb) and `workflow_revisions` (`(workflow_id, revision)` primary key, `config` jsonb, `hash`, `warnings` jsonb, `source`, `agent_id`, `updated_by`, `user_id`).
- Maximum config payload size is bounded by `Configs:MaxConfigBytes` (default `1,048,576` bytes / 1 MB).
- Optimistic concurrency uses `ETag` / `If-Match` headers on `PUT /api/v1/workflows/{workflowId}/config`, returning `412 Precondition Failed` on stale writes.
- Config updates are logged to `portal_actions`.

| Method | Path | Permission | Description |
| --- | --- | --- | --- |
| `GET` | `/api/v1/workflows` | `data.read` | Lists all workflows with latest revision metadata and summary fields. |
| `GET` | `/api/v1/workflows/{workflowId}` | `data.read` | Returns the latest revision config document and `ETag`. |
| `GET` | `/api/v1/workflows/{workflowId}/revisions` | `operations.read` | Lists revision history for a workflow. |
| `GET` | `/api/v1/workflows/{workflowId}/revisions/{revision}` | `operations.read` | Returns a specific revision document. |
| `GET` | `/api/v1/workflows/{workflowId}/diff` | `operations.read` | Computes a structured diff between two revisions of a workflow. |
| `PUT` | `/api/v1/workflows/{workflowId}/config` | `workflows.manage` | Validates and stores a new revision (supports `If-Match` -> `412`). |
| `PUT` | `/api/v1/workflows/{workflowId}/thresholds` | `workflows.manage` | Updates per-workflow Overview attention threshold overrides stored in `workflows.thresholds`. |

## Source Cursors and Read Leases

Implemented in `src/Fbmcp.Api.Core/Runs/SourceCursors.cs` and stored in `source_cursors`:

- Workflows that incrementally read external sources (APIs, databases, plugs) track a single cursor (`fingerprint`, `cursor`, `cursor_run_id`, `cursor_agent_id`, `saved_at`) and an exclusive read lease (`lease_agent_id`, `lease_run_id`, `lease_until`).
- Agents acquire, release, and advance cursors via the Agent API (`/workflows/{workflowId}/source/lease`, `/workflows/{workflowId}/source/cursor`).
- Operators inspect or reset source state via:
  - `GET /api/v1/workflows/{workflowId}/source` (`workflows.manage`): returns current cursor and active lease state.
  - `DELETE /api/v1/workflows/{workflowId}/source/cursor` (`workflows.manage`): clears the saved cursor so the next run reads from the start.

## Workflow Groups

Implemented in `src/Fbmcp.Api.Core/WorkflowGroups/WorkflowGroupService.cs` and `src/Fbmcp.Api/Operator/WorkflowGroupEndpoints.cs`:

- Stored per user in `workflow_groups` (`owner_id`, `groups` jsonb, `version` concurrency token).
- Used by the portal to organize workflows into named folders/groups per user.

| Method | Path | Permission | Description |
| --- | --- | --- | --- |
| `GET` | `/api/v1/workflow-groups` | `own.manage` | Returns the signed-in user's workflow groups and `ETag`. |
| `PUT` | `/api/v1/workflow-groups` | `own.manage` | Replaces the signed-in user's workflow groups (`412` on `If-Match` version mismatch). |
