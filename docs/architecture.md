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
```

- Agents use tokens issued by fbmcp-c. People and fbmcp-ai use Keycloak tokens, checked by fbmcp-a. Neither is accepted on the other's paths.
- fbmcp-c never calls an agent; agents poll.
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
- **License refresh** runs every `License:RefreshSeconds`.

## Settings

Sections: `ConnectionStrings:Database`, `Database:MigrateOnStartup`, `Auth`, `Cors:Origins`, `Portal:Path`, `Agents`, `Work`, `Configs`, `Retention`, `RateLimit:ApiPerMinute`, `ForwardedHeaders:KnownProxies`, `Ingest:Writers`, `Sandbox` and `License`. When it runs as a Windows service, settings are read next to the program.

See [system.md](system.md) for the system around it and [deploy.md](deploy.md) for installing it.
