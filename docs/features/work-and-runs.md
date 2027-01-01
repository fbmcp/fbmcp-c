# Work Queue, Leases, Runs, and Live Streams

`fbmcp-c` coordinates on-demand and scheduled workflow executions across connected `fbmcp-w` agents, tracks run lifecycles, and streams live updates over Server-Sent Events (SSE).

## Work Queue and Lease Lifecycle

Implemented in `src/Fbmcp.Api.Core/Work/WorkService.cs`, `src/Fbmcp.Api/Jobs/Jobs.cs` (`LeaseExpiryJob`), and `src/Fbmcp.Api/Operator/WorkflowAndWorkEndpoints.cs`:

- Work items are stored in `work_items` with PostgreSQL `xmin` row-version concurrency and check constraints:
  - `status IN ('pending', 'claimed', 'finished', 'cancelled', 'abandoned')`
  - `attempts <= max_attempts`
- **Creation**: `POST /api/v1/work` (`operations.manage`) enqueues a work item for a `workflowId` (optional `revision`, `targetAgentId`, `archives`, `sets`, and idempotent `requestId` unique index).
- **Offer & Claim**: Agents long-poll `GET /agents/{agentId}/work`. Matching pending items are offered for `Work:OfferSeconds` (default `60s`), then claimed via `POST /work/{workId}/claim` for `Work:LeaseSeconds` (default `60s`).
- **Renewal & Cancellation**: Agents renew leases via `POST /work/{workId}/lease`. When an operator calls `POST /api/v1/work/{workId}/cancel`, pending items cancel immediately and claimed items set `cancel_requested = true`, which is returned in the next lease renewal response.
- **Expiry**: `LeaseExpiryJob` runs every `Work:ExpiryCheckSeconds` (default `10s`). Expired leases are returned to `pending` if `attempts < max_attempts` (default `3`), or marked `abandoned` otherwise.
- **Retry**: `POST /api/v1/work/{workId}/retry` (`operations.manage`) re-enqueues a finished, cancelled, or abandoned item.

| Method | Path | Permission | Description |
| --- | --- | --- | --- |
| `POST` | `/api/v1/work` | `operations.manage` | Creates a new work item. |
| `GET` | `/api/v1/work` | `data.read` | Lists work items with filtering and pagination. |
| `GET` | `/api/v1/work/{workId}` | `data.read` | Returns one work item's details and lease status. |
| `POST` | `/api/v1/work/{workId}/cancel` | `operations.manage` | Cancels a pending work item or signals cancellation to a claimed lease. |
| `POST` | `/api/v1/work/{workId}/retry` | `operations.manage` | Creates a retry for a completed/failed work item. |

## Runs and Run Events

Implemented in `src/Fbmcp.Api.Core/Runs/RunService.cs`, `RunStore.cs`, and `src/Fbmcp.Api/Operator/DataEndpoints.cs`:

- Each execution has a 26-character ULID `run_id` in `runs` (`origin`, `work_id`, `cycle_id`, `agent_id`, `workflow_id`, `config_hash`, `status`, `result` jsonb, `dedupe` state).
- Sequenced progress events posted by agents are stored in `run_events (run_id, seq)`.

| Method | Path | Permission | Description |
| --- | --- | --- | --- |
| `GET` | `/api/v1/runs` | `data.read` | Lists runs filtered by workflow, agent, origin, cycle, or time window. |
| `GET` | `/api/v1/runs/{runId}` | `data.read` | Returns run metadata and result JSON. |
| `GET` | `/api/v1/runs/{runId}/events` | `operations.read` | Lists ordered events for a run. |

## Live Updates (SSE)

Implemented in `src/Fbmcp.Api/Operator/StreamEndpoints.cs` (gated by the `liveSse` entitlement flag):

| Method | Path | Permission | Description |
| --- | --- | --- | --- |
| `GET` | `/api/v1/stream/runs/{runId}` | `operations.read` | Streams live `run_events` for a specific run as SSE frames. |
| `GET` | `/api/v1/stream/work` | `data.read` | Streams live work queue status changes as SSE frames. |
| `GET` | `/api/v1/stream/alerts` | `operations.read` | Streams live server-side alert state updates as SSE frames. |

The work and alert streams read up to 500 changes at a time and always send every change of the same moment. The event id moves to a moment only with its last change, so a reconnect with `Last-Event-ID` misses none and can repeat some.
