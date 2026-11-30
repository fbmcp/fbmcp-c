# fbmcp-c

The remote API of [fbmcp-w](../fbmcp-w) agents, and the backend of the fbmcp portal: config sync, remote work
with leases, run events and results, the filtered rows and summaries with their hashes, similarity search
(SimHash and embeddings), and an off-machine copy of every agent's audit trail with its hash chain checked.

ASP.NET Core on .NET 10, EF Core (code-first), PostgreSQL 17+ with pgvector, Keycloak (OIDC) for portal users.
Runs as a Windows service. The design is in [docs/plan.md](docs/plan.md); rules for contributors in [AGENTS.md](AGENTS.md).

## Build and test

```sh
dotnet build
dotnet test     # PostgreSQL with pgvector on localhost, or FBMCPC_TEST_POSTGRES="Host=...;Username=...;Password=..."
```

## Run

```sh
dotnet run --project src/Fbmcp.Api
```

Settings are in `src/Fbmcp.Api/appsettings.json`; put local ones in `appsettings.Local.json` (not committed).
Installing on Windows: [docs/deploy.md](docs/deploy.md).

## APIs

| Document | For |
|---|---|
| `/openapi/agent.json` ([docs/api/agent.openapi.json](docs/api/agent.openapi.json)) | fbmcp-w agents; follows [docs/api/agent-contract.yaml](docs/api/agent-contract.yaml) |
| `/openapi/ingest.json` | fbmdr's http reporter, sending rows and summaries |
| `/openapi/operator.json` | the portal (`/api/v1/...`) |
