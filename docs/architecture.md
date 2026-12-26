# Architecture

fbmcp-c is one ASP.NET Core host (.NET 10) in front of one PostgreSQL database. It serves three APIs (agent, ingest, operator), two event streams and background jobs, and can run fbmcp-w as a sandbox. It runs as a Windows service, and also on macOS, Linux and in Docker.

```mermaid
flowchart LR
  w["fbmcp-w agents"] --> agentapi["Agent API"]
  w --> ingest["Ingest API"]
  daph["daph"] --> op["Operator API + SSE"]
  ai["fbmcp-ai"] --> op
  agentapi --> pg[("PostgreSQL")]
  ingest --> pg
  op --> pg
  op -. "token checks" .-> a["fbmcp-a"]
  op --> sbx["sandbox"]
  jobs["Automatic reports job"] --> pg
  jobs -. "AI summary" .-> assist["fbmcp-assist"]
  homes["Homes job"] --> pg
  homes -. "adverts to compare" .-> ml["fbmcp-ml"]
```

- Agents use tokens issued by fbmcp-c. People and fbmcp-ai use Keycloak tokens, checked by fbmcp-a. Neither is accepted on the other's paths.
- fbmcp-c calls fbmcp-assist for one thing, the AI summary of an automatic report, with a secret of its own. It sends the report's text and gives no access to data.
- fbmcp-c calls the optional fbmcp-ml to compare the adverts of agencies ([features/homes.md](features/homes.md)), and passes on the portal's own questions to it (`/api/v1/ml`).
- fbmcp-c never calls an agent; agents poll. It never calls the APIs and databases workflows read either: it stores each source's cursor and read lease (`source_cursors`).
- Users' own documents (dashboards, saved filters, workflow groups, report documents) and the assistant's notes per vertical are rows with a version; a save names the version it replaces (`If-Match`), so two editors never overwrite each other unseen.

## Request path

1. Kestrel accepts the request (body limit 32 MB); compressed bodies are decompressed.
2. The endpoint's policy picks the auth scheme: agent token for agent and ingest paths, the fbmcp-a-checked token for `/api/v1`.
3. The endpoint validates the input and calls one service in a DI scope.
4. The service works in one database transaction, with row locks where two callers could race.
5. Errors are RFC 7807 problem details.

## Background jobs

- **Lease expiry** returns expired work leases every `Work:ExpiryCheckSeconds`.
- **Maintenance** refreshes statistics and applies retention at start and every `Retention:IntervalHours`.
- **Automatic reports** makes the due reports every `AutoReports:IntervalSeconds` and asks fbmcp-assist for their AI summaries ([features/automatic-reports.md](features/automatic-reports.md)).
- **Area prices** answer from the stored rows of a city's registered sales and rents, or from the adverts online now in a city without a register, with the areas of `Homes/Places` ([features/homes.md](features/homes.md)). No job runs for them.
- **Homes** looks for new reads of agencies' listings every `Homes:IntervalSeconds` and finds the adverts of one home ([features/homes.md](features/homes.md)).
- **License refresh** runs every `License:RefreshSeconds`.
- **Dedupe** handles the ended runs of `dedupe` workflows every `Dedupe:IntervalSeconds` (5): in batches of `Dedupe:MaxRows` rows, it keeps each row once, moves replaced versions to `row_history` and rebuilds the runs' totals from the kept rows ([features/datasets.md](features/datasets.md#rows-read-again-dedupe)).

```mermaid
sequenceDiagram
  participant A as Agent
  participant I as Ingest API
  participant D as Dedupe job
  participant P as PostgreSQL
  A->>I: segments (every row)
  I->>P: store rows, run pending again
  A->>I: run result
  I->>P: failed or cancelled: drop the run's data; else pending
  loop every 5 s, one workflow at a time
    D->>P: lock, read pending runs and their days
    D->>P: drop repeats, move replaced versions to row_history
    D->>P: rebuild totals, mark done
  end
```

## Settings

Sections: `ConnectionStrings:Database`, `Database:MigrateOnStartup`, `Auth`, `Cors:Origins`, `Portal:Path`, `Agents`, `Work`, `Configs`, `Retention`, `RateLimit:ApiPerMinute`, `ForwardedHeaders:KnownProxies`, `Ingest:Writers`, `Sandbox`, `License` and `Dedupe`. When it runs as a Windows service, settings are read next to the program.

See [system.md](system.md) for the system around it and [deploy.md](deploy.md) for installing it.
