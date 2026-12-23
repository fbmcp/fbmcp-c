# Agent API

The agent API is what fbmcp-w calls. The contract belongs to fbmcp-w; fbmcp-c serves its exact paths and keeps a copy in `docs/api/agent-contract.yaml`. A test compares the served document (`/openapi/agent.json`) with that copy.

| Call | What fbmcp-c does | Details |
|---|---|---|
| `GET /workflows/{id}/config` | Latest revision with an `ETag`. 404 when none; 403 for a workflow the agent did not register. | [configs.md](configs.md) |
| `GET /workflows/{id}/config/{revision}` | One exact revision; 403 for a workflow the agent did not register. | [configs.md](configs.md) |
| `POST /agents/{agentId}/register` | Records the agent; 409 when another session is active. `native` holds the library versions and storage details; `GET /agents` returns it unchanged. | [auth.md](auth.md) |
| `GET /agents/{agentId}/work?wait=N` | Long-poll up to N seconds (0 to 60, default 30). 200 with an item, or 204. | [work-and-leases.md](work-and-leases.md) |
| `POST /work/{workId}/claim` | A lease, or 409 (also for work of a workflow the agent did not register). | [work-and-leases.md](work-and-leases.md) |
| `POST /work/{workId}/lease` | Renews the lease and says whether to cancel, or 409. | [work-and-leases.md](work-and-leases.md) |
| `POST /runs/{runId}/events` | Stores events; `run.result` finishes the work. 204. | [runs.md](runs.md) |
| `POST /audit/batches` | Stores audit entries that chain; answers `acceptedThroughSeq`. | [audit.md](audit.md) |
| `POST /workflows/{id}/source/lease` | Takes or renews a source's read lease and returns its cursor; 409 while another run reads it. | [sources.md](sources.md) |
| `DELETE /workflows/{id}/source/lease` | Ends a run's read lease without a cursor. 204. | [sources.md](sources.md) |
| `PUT /workflows/{id}/source/cursor` | Stores the cursor once every row of the run is stored (409 until then), and ends the lease; 412 when the lease was lost. | [sources.md](sources.md) |

## Rules every call follows

- **Auth.** The agent's token as `Authorization: Bearer <token>` or `X-Api-Key: <token>` ([auth.md](auth.md)).
- **One agent per token.** Every agent id in the path or body must be the token's agent, or the answer is 403.
- **Status codes.** Only the contract's codes, plus 400 (malformed), 401 (token), 403 (wrong or disabled agent) and 404 (unknown id).
- **Safe to receive twice.** The agent retries 408, 429, 5xx and network errors, so every write is idempotent: a repeated claim by the same agent gets a fresh lease, a repeated register with the same `sessionId` succeeds, and events and audit entries are keyed by `seq`.
