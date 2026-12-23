# The fbmcp system, seen from fbmcp-c

fbmcp finds lines in log archives, and records in APIs and databases, and shows what it found. fbmcp-c is the only server in the system, and the only part with a database.

```mermaid
flowchart LR
  w["fbmcp-w agents"] -- "agent token" --> c
  daph["daph"] -- "user token" --> c
  ai["fbmcp-ai"] -- "exchanged token" --> c
  c["fbmcp-c"] --> pg[("PostgreSQL")]
  c -. "token and role checks" .-> a["fbmcp-a"]
  a -. "Keycloak" .-> kc["identity"]
```

It does four things:

1. **Control plane** for agents: workflow configs with revisions, agent registration, work items with leases, and per API or database source its cursor and read lease.
2. **Result store**: run events and results, matched rows as segments, summaries, categories, dataset measures and rule rows.
3. **Audit copy**: an off-machine copy of each agent's audit trail, with its hash chain checked.
4. **Backend of daph and fbmcp-ai**: lists, charts, row search, dashboards, report documents, the assistant's notes per vertical and its ratings, live updates and the sandbox.

## Interfaces

- **Agent API.** Agents always call out; fbmcp-c never calls an agent. The contract belongs to fbmcp-w; fbmcp-c keeps a copy and a test checks the served API against it ([features/agent-api.md](features/agent-api.md)).
- **Sources.** Agents read the APIs and databases; fbmcp-c never connects to them. It keeps how far each was read and lets one run read it at a time ([features/sources.md](features/sources.md)).
- **Ingest API.** Agents send rows as compressed segments, plus summaries, categories, measures and rules ([features/ingest.md](features/ingest.md)). For a `dedupe` workflow fbmcp-c stores each row once and computes the totals from the rows it keeps ([features/datasets.md](features/datasets.md)).
- **Operator API.** daph reads and writes through `/api/v1/`; its client is generated from the committed OpenAPI document ([features/operator-api.md](features/operator-api.md)).
- **AI access.** fbmcp-query, fbmcp-admin and fbmcp-assist call `/api/v1/` as the signed-in user, with a token exchanged by fbmcp-a, so the user's roles decide what they may read or change ([features/auth.md](features/auth.md)). fbmcp-assist also reads each vertical's notes from here ([features/assistant.md](features/assistant.md)).
- **Event streams.** Runs and work items change live over Server-Sent Events ([features/live-updates.md](features/live-updates.md)).
- **Sandbox.** With an agent binary and its licenses installed, operators run a config on a sample without an agent ([features/sandbox.md](features/sandbox.md)).

See [architecture.md](architecture.md) for the inside of fbmcp-c, and [data-flow.md](data-flow.md) for one log line on its way through.
