# The fbmcp system, seen from fbmcp-c

fbmcp finds lines in log archives and shows what it found. The whole system, with every repository and every flow,
is described in daph's [system architecture](../../daph/docs/system.md). This page shows where fbmcp-c fits in it.

| Repository | Job |
|---|---|
| fbme, fbmp, fbmdr | Native libraries: extract from archives, parse logs, report records. fbmcp-c never loads them. |
| fbmcp-w | The agent. Runs workflows with the three libraries, and talks to fbmcp-c. |
| **fbmcp-c** | **This repository.** The agents' remote API, the store of rows and summaries, and the backend of daph and fbmcp-ai. |
| daph | The portal. |
| fbmcp-ai | AI access: fbmcp-assist (daph's AI mode), fbmcp-query (read the data), fbmcp-admin (configure), and local MCP servers. |
| fbmcp-l | License keys and issuing. fbmcp-c's and daph's public keys are compiled into fbmcp-c. |
| fbmcp-docker | Runs fbmcp-c with PostgreSQL, Keycloak, daph and fbmcp-ai. |

## How fbmcp-c connects

```mermaid
flowchart LR
  subgraph agents["Agent machines"]
    w["fbmcp-w<br/>(+ libfbme, libfbmp, libfbmdr)"]
  end
  subgraph c["fbmcp-c"]
    agentapi["agent API"]
    ingest["ingest API"]
    op["operator API /api/v1<br/>+ SSE"]
    sbx["sandbox"]
  end
  pg[("PostgreSQL 17+")]
  kc["Keycloak"]
  a["fbmcp-a"]
  daph["daph (browser)"]
  query["fbmcp-query"]
  admin["fbmcp-admin"]
  assist["fbmcp-assist"]
  wbin["fbmcp-w binary"]

  w -- "HTTPS, agent token, outbound only:<br/>config, register, work, leases,<br/>run events, audit" --> agentapi
  w -- "row segments (binary, zstd),<br/>summaries, categories, measures,<br/>rules, snapshots (JSON)" --> ingest
  daph -- "user token: JSON + SSE" --> op
  query -- "GET only, exchanged token" --> op
  admin -- "configs, agents, licenses,<br/>exchanged token" --> op
  assist -- "POST tiles/check,<br/>exchanged token" --> op
  c --> pg
  op -. "checks tokens and roles" .-> a["fbmcp-a"]
  a -. "JWKS, token exchange, users" .-> kc
  sbx -- "child process" --> wbin
```

- **Agent API.** fbmcp-w always calls out; fbmcp-c never calls an agent. The contract is fbmcp-w's: fbmcp-c keeps a
  copy in `docs/api/agent-contract.yaml` and a test checks the served API against it. See
  [features/agent-api.md](features/agent-api.md).
- **Ingest API.** The agent sends the matched rows as compressed segments to `/ingest/segments`, and its summaries,
  categories and rule rows through fbmdr's `http` reporter. It posts a dataset's measures to `/ingest/measures` itself
  ([features/measures.md](features/measures.md)). See [features/ingest.md](features/ingest.md).
- **Operator API.** daph reads and writes everything through `/api/v1/`. Its TypeScript client is generated from
  `docs/api/operator.openapi.json`. See [features/operator-api.md](features/operator-api.md).
- **Workflow views.** A config's `dataset.views` are the charts its owners chose, as tile specs. fbmcp-c checks them
  with the dashboards' tile rules when the config is stored; daph shows and edits them. See
  [features/configs.md](features/configs.md).
- **AI access.** fbmcp-query reads `/api/v1/` like daph does, with GET calls only. Its `build_report` tool reads
  `/api/v1/reports` ([features/reports.md](features/reports.md)), which daph does not use. fbmcp-admin and fbmcp-assist call
  the same API. All three call as the signed-in user: fbmcp-a exchanges the user's token for one meant for fbmcp-c,
  so the user's roles decide what they may read or change. fbmcp-c needs no code for them.
- **Event streams.** daph follows runs and work items live through Server-Sent Events. See
  [features/live-updates.md](features/live-updates.md).
- **Identity.** Keycloak signs people in. fbmcp-a checks every portal token, reads the user's roles and the realm's
  users, and exchanges tokens between services; fbmcp-c asks it and keeps only the user's id and name. Agents use
  their own tokens, issued by fbmcp-c (90 days by default, a year at most). Each user may send
  `RateLimit:ApiPerMinute` requests a minute to `/api/v1`, and every refused request is logged to `Fbmcp.Security`.
  See [features/auth.md](features/auth.md).
- **Configs.** Workflow configs are written only through `/api/v1/` by operators; agents only pull them. See
  [features/configs.md](features/configs.md).
- **Sandbox.** When an fbmcp-w binary and its licenses are installed next to fbmcp-c, operators can run a config on a
  sample without an agent. See [features/sandbox.md](features/sandbox.md).

## What crosses fbmcp-c

```mermaid
sequenceDiagram
  autonumber
  participant W as fbmcp-w
  participant C as fbmcp-c
  participant DB as PostgreSQL
  participant D as daph / fbmcp-ai

  D->>C: POST /api/v1/work
  C->>DB: pending work item
  W->>C: GET /agents/{id}/work (long-poll)
  C-->>W: offered item
  W->>C: POST /work/{id}/claim
  loop while running
    W->>C: POST /work/{id}/lease
    W->>C: POST /runs/{id}/events
    C-->>D: SSE /api/v1/stream/runs/{id}
    W->>C: POST /ingest/segments, /ingest/summaries, ...
    C->>DB: segments, summary rows
  end
  W->>C: run.result
  C-->>D: SSE /api/v1/stream/work
  W->>C: POST /audit/batches
  C->>DB: audit copy, chain checked
  D->>C: GET /api/v1/summaries/totals, /rows/histogram, ...
  C->>DB: aggregate
  C-->>D: aggregates
```

## Where fbmcp-c fits

fbmcp-c is the only server in the system with a database. It does four things:

1. It is the **control plane** for agents: workflow configs with revisions, agent registration, work items with leases.
2. It is the **store** of results: run events and results, matched rows (as segments), summaries, categories, dataset
   measures and rule rows.
3. It keeps an **off-machine copy** of each agent's audit trail and checks its hash chain.
4. It is the **backend of daph and fbmcp-ai**: lists, charts, row search, dashboards, live updates, the sandbox, and
   optionally the portal's static files.

No code is shared between fbmcp-c and fbmcp-w. The segment format and the audit format are written twice, once in each
repository, and pinned by tests and test data (`tests/TestData/audit/`).

See [architecture.md](architecture.md) for the inside of fbmcp-c, and [data-flow.md](data-flow.md) for one log line on
its way through.
