# The fbmcp system

fbmcp finds lines in log archives and shows what it found. Seven repositories work together. Each one has one job.

| Repository | What it is | Job |
|---|---|---|
| fbme | C++ library with a C API | Pulls selected files out of ZIP and CAB archives (also nested: a ZIP inside a CAB and the reverse). |
| fbmp | C++20 library with a C API | Parses log files of any format into one record shape (time, attributes, raw line) and filters them. |
| fbmdr | C++17 library with a C API | Turns JSON or NDJSON records into typed columns and reports them to CSV, SQLite, HTTP and more. |
| fbmcp-w | .NET program (`fbmcp`) | The agent. Runs workflows: fbme extracts, fbmp parses and filters, fbmdr reports. Talks to fbmcp-c. |
| **fbmcp-c** | ASP.NET Core service | **This repository.** The agents' remote API, the store of rows and summaries, and the portal's backend. |
| daph | Angular single-page app | The portal. Charts of what the agents found, and settings (workflow configs, agents, work). |
| fbmcp-ai | ASP.NET Core service (MCP server `fbmcp-query`) | AI access. Answers questions such as "errors per terminal last week" by reading the operator API. Read-only, keeps no data. |

## How they connect

```
            C API (P/Invoke, same process)
   fbme ─┐
   fbmp ─┼──────────────► fbmcp-w (agent, on the machine with the archives)
  fbmdr ─┘                    │
                              │  HTTPS, agent token, outbound only
                              │   - agent API: config, register, work, leases, run events, audit
                              │   - ingest API: row segments (binary), summaries (JSON)
                              ▼
                          fbmcp-c ──── PostgreSQL 17+
                              ▲
                              │  HTTPS, Keycloak access token
                              │   - operator API /api/v1/ (JSON)
                              │   - Server-Sent Events /api/v1/stream/...
                    ┌─────────┴─────────┐
                    │                   │  (exchanged user token, GET only)
            daph (browser)      fbmcp-query (fbmcp-ai) ◄── MCP ── AI assistants
   (people sign in to Keycloak with OIDC and PKCE, in daph or in their AI assistant)
```

- **Libraries.** fbme, fbmp and fbmdr are native libraries. fbmcp-w loads them and calls their C APIs in its own process. fbmcp-c never loads them.
- **Agent API.** fbmcp-w always calls out; fbmcp-c never calls an agent. The contract is fbmcp-w's: fbmcp-c keeps a copy in `docs/api/agent-contract.yaml` and a test checks the served API against it. See [features/agent-api.md](features/agent-api.md).
- **Ingest API.** The agent sends the matched rows as compressed segments to `/ingest/segments`, and its summaries to `/ingest/summaries` through fbmdr's `http` reporter. See [features/ingest.md](features/ingest.md).
- **Operator API.** daph reads and writes everything through `/api/v1/`. Its TypeScript client is generated from `docs/api/operator.openapi.json`. See [features/operator-api.md](features/operator-api.md).
- **AI access.** fbmcp-query, the MCP server in fbmcp-ai, reads `/api/v1/` like daph does, with GET calls only. It keeps no data, never talks to agents, and calls fbmcp-c as the signed-in user: Keycloak exchanges the user's token for one meant for fbmcp-c, so fbmcp-c still decides what each user may read. See [fbmcp-query](../../fbmcp-ai/mcp/fbmcp-query). fbmcp-c needs no code for it: the user's roles and the operator API decide what it can read.
- **Event streams.** daph follows runs and work items live through Server-Sent Events. See [features/live-updates.md](features/live-updates.md).
- **Identity.** Keycloak signs portal users in. Agents use their own tokens, issued by fbmcp-c. See [features/auth.md](features/auth.md).

## Where fbmcp-c fits

fbmcp-c is the only server in the system and the only part with a database. It does four things:

1. It is the **control plane** for agents: workflow configs with revisions, agent registration, work items with leases.
2. It is the **store** of results: run events and results, matched rows (as segments), and summaries.
3. It keeps an **off-machine copy** of each agent's audit trail and checks its hash chain.
4. It is the **backend of daph**: lists, charts, row search, live updates, and optionally the portal's static files. The same operator API also serves fbmcp-ai's MCP server.

No code is shared between fbmcp-c and fbmcp-w. The segment format and the audit format are written twice, once in each repository, and pinned by tests and test data (`tests/TestData/audit/`).

See [architecture.md](architecture.md) for the inside of fbmcp-c, and [data-flow.md](data-flow.md) for one log line on its way through.
