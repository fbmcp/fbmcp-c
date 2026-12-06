# Agent API

The agent API is what fbmcp-w calls. The contract belongs to fbmcp-w: fbmcp-c serves its exact paths (`src/Fbmcp.Api/Agents/AgentEndpoints.cs:32`) and keeps a copy of it in `docs/api/agent-contract.yaml`. `tests/Fbmcp.Api.ContractTests` compares the served document (`/openapi/agent.json`) with that copy. A contract change is made in fbmcp-w first.

| Call | What fbmcp-c does | Details |
|---|---|---|
| `GET /workflows/{id}/config` | Latest revision with an `ETag`. 404 when none. | [configs.md](configs.md) |
| `GET /workflows/{id}/config/{revision}` | One exact revision. | [configs.md](configs.md) |
| `PUT /workflows/{id}/config` | New revision, guarded by `If-Match` or `If-None-Match: *`; else 412. | [configs.md](configs.md) |
| `POST /agents/{agentId}/register` | Records the agent; 409 when another session is active. `native` holds the library versions and `native.storage` `{retentionDays, storageBytes, archives}`, which fbmcp-w sends again every 10 minutes; `GET /agents` returns it unchanged for the portal's Coverage page. | [auth.md](auth.md) |
| `GET /agents/{agentId}/work?wait=N` | Long-poll up to N seconds (0 to 60, default 30). 200 with an item, or 204. | [work-and-leases.md](work-and-leases.md) |
| `POST /work/{workId}/claim` | A lease, or 409. | [work-and-leases.md](work-and-leases.md) |
| `POST /work/{workId}/lease` | Renews the lease and says whether to cancel, or 409. | [work-and-leases.md](work-and-leases.md) |
| `POST /runs/{runId}/events` | Stores events; `run.result` finishes the work. 204. | [runs.md](runs.md) |
| `POST /audit/batches` | Stores audit entries that chain; answers `acceptedThroughSeq`. | [audit.md](audit.md) |

## Rules every call follows

- **Auth.** The agent's token as `Authorization: Bearer <token>` or `X-Api-Key: <token>`. See [auth.md](auth.md).
- **One agent per token.** Every agent id in the path or body must be the token's agent, or the answer is 403.
- **Status codes.** Only the contract's codes, plus 400 (malformed), 401 (token), 403 (wrong or disabled agent) and 404 (unknown id).
- **Safe to receive twice.** fbmcp-w retries 408, 429, 5xx and network errors. So every write is idempotent: a repeated claim by the same agent gets a fresh lease, a repeated register with the same `sessionId` succeeds, and events and audit entries are keyed by `seq`.

## Example: a poll that gets work

```http
GET /agents/lab-01/work?wait=30
Authorization: Bearer fbc_...

200 OK
{"workId":"01JDX...","workflowId":"atm-errors","revision":null,
 "archives":["D:/in/T42_2026-11-30.zip"],"sets":[],"requestedBy":"alice"}
```

The agent then claims it, renews the lease while it runs, posts events, and ends with `run.result`.
