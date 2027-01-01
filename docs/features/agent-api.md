# Agent API

The Agent API implements the HTTP contract consumed by `fbmcp-w` agents (`src/Fbmcp.Api/Agents/AgentEndpoints.cs`, OpenAPI document `/openapi/agent.json`, verified against `docs/api/agent-contract.yaml` by `Fbmcp.Api.ContractTests`).

## Authentication and Licensing

- All routes require the `agent` authorization policy (`AgentTokenHandler`, accepting `Authorization: Bearer <token>` or `X-Api-Key: <token>`).
- Disabled agents authenticate but receive `403 Forbidden`.
- All routes require a usable `fbmcp-c` license (`403 Forbidden` when unusable).
- No rate limit is applied. The agent beside `fbmcp-c` uses its local port; an agent elsewhere comes through the proxy.
- Agents can only act on their own `agentId` and on workflows they have registered (`AgentWorkflows.ServesAsync`); cross-agent or unregistered-workflow calls return `403`.

## Endpoints

| Method | Path | Operation | Description |
| --- | --- | --- | --- |
| `POST` | `/agents/{agentId}/register` | `registerAgent` | Registers an agent session (`sessionId`, `host`, `fbmcpVersion`, `native` library versions, `workflows`, `maxConcurrentRuns`, `licenses`). Returns `204` on success or `409` if another active session holds the same `agentId` within `Agents:ActivityWindowSeconds` (default `90s`). |
| `GET` | `/agents/{agentId}/workflows` | `getAgentWorkflows` | Returns the ids of the workflows assigned to the agent (`workflows`), the latest config revision of each (`revisions`, `0` when it has none), and a hash of both (`state`). Answers `403` for another agent's id and for an unknown or disabled agent. |
| `GET` | `/workflows/{workflowId}/config` | `getWorkflowConfig` | Returns the latest workflow revision and `ETag` header for a workflow the agent serves. Agents only read configs; configs are authored via the operator API. |
| `GET` | `/workflows/{workflowId}/config/{revision}` | `getWorkflowConfigRevision` | Returns a specific workflow config revision (`revision >= 1`). |
| `GET` | `/agents/{agentId}/work?wait=30&configs=<state>` | `pollWork` | Long-polls for pending work (`wait` in `0..60` seconds, default `30`). Updates agent last-seen activity. Returns `200` with a `WorkItemDocument` (`workId`, `workflowId`, `revision`, `archives`, `sets`, `requestedBy`, `requestId`) or `204` if none is available. Every answer carries the agent's current `state` in `X-Fbmcp-Configs`. When `configs` is sent and is not that state, the poll ends at once, so an agent learns of a changed config or assignment within `Work:PollCheckMilliseconds`. |
| `POST` | `/work/{workId}/claim` | `claimWork` | Claims an offered or pending work item for `agentId`. Returns `200` with `LeaseDocument` (`leaseId`, `leaseSeconds`, `expiresAt`, `cancelRequested`), `409` on conflict, or `404` if unknown. |
| `POST` | `/work/{workId}/lease` | `renewLease` | Renews an active lease using `agentId` and `leaseId`. Returns the updated `LeaseDocument` including `cancelRequested`. |
| `POST` | `/runs/{runId}/events` | `postRunEvents` | Appends sequenced run events (`seq >= 1`, `type`, `time`, `data`) for a ULID `runId` and `workId`. Returns `204`, `404`, or `403`. |
| `POST` | `/audit/batches` | `postAuditBatch` | Appends a batch of hash-chained audit entries for `agentId` via `AuditChainService`. Returns `200` with `{ "acceptedThroughSeq": <long> }`. |
| `POST` | `/workflows/{workflowId}/source/lease` | `takeSourceLease` | Acquires the exclusive read lease for a source workflow (`Sources:LeaseSeconds`, default `300s`, min `30s`) and returns the current cursor (`fingerprint`, `cursor`, `runId`, `savedAt`) if present. Returns `409` if busy. |
| `DELETE` | `/workflows/{workflowId}/source/lease?runId=...` | `releaseSourceLease` | Releases an active source read lease when a run fails or is cancelled without advancing the cursor. |
| `PUT` | `/workflows/{workflowId}/source/cursor` | `saveSourceCursor` | Persists the updated source cursor (`runId`, `fingerprint`, `cursor`, `rows`) and ends the lease once all ingested rows are stored. Returns `409` if rows are not yet stored, `412` if the lease was lost. |

## Configuration

- `Agents:ActivityWindowSeconds` (default `90`): window during which another session of the same `agentId` counts as active.
- `Work:LeaseSeconds` (default `60`), `Work:OfferSeconds` (default `60`), `Work:PollCheckMilliseconds` (default `1000`).
- `Sources:LeaseSeconds` (default `300`).
