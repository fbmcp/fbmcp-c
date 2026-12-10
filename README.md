# fbmcp-c

fbmcp-c is the remote API of [fbmcp-w](../fbmcp-w) agents and the backend of the fbmcp portal ([daph](../daph)). It syncs workflow configs, hands out work with leases, stores run events and results, the matched rows (as compressed segments), summaries and category counts, and keeps an off-machine copy of every agent's audit trail with its hash chain checked.

ASP.NET Core on .NET 10, EF Core, PostgreSQL 17+. Portal users' tokens and roles come from [fbmcp-a](../fbmcp-a). Runs as a Windows service.

**In the system:** the only server; fbmcp-w agents call it, daph reads and writes through it ([docs/system.md](docs/system.md)).

## Build, test, run

```sh
dotnet build src/Fbmcp.Api
dotnet test tests/Fbmcp.Api.Tests tests/Fbmcp.Api.IntegrationTests tests/Fbmcp.Api.ContractTests
dotnet run --project src/Fbmcp.Api
```

- The build needs fbmcp-a's source next to this repository (`../fbmcp-a`), for its client library (`Auth/`). CI
  checks it out from `.github/dependencies.env` (`FBMCP_A_REF`).
- The tests need PostgreSQL. They create and drop their own databases on `FBMCPC_TEST_POSTGRES` (an Npgsql connection string, default `Host=localhost`).
- `FBMCPC_UPDATE_OPENAPI=1 dotnet test` rewrites `docs/api/*.openapi.json` after an intended API change.
- The host needs the system's `libzstd`.
- Settings are in `src/Fbmcp.Api/appsettings.json`; put local ones in `appsettings.Local.json` (not committed).
- New migration: `dotnet ef migrations add <Name> --project src/Fbmcp.Api.Data -o Migrations`.
- `bench/Fbmcp.Api.Bench` loads generated rows as segments and times the portal's queries ([docs/performance/benchmarks.md](docs/performance/benchmarks.md)).

## APIs

| Document | For |
|---|---|
| `/openapi/agent.json` ([docs/api/agent.openapi.json](docs/api/agent.openapi.json)) | fbmcp-w agents; follows [docs/api/agent-contract.yaml](docs/api/agent-contract.yaml) |
| `/openapi/ingest.json` ([docs/api/ingest.openapi.json](docs/api/ingest.openapi.json)) | Rows, summaries and categories from agents |
| `/openapi/operator.json` ([docs/api/operator.openapi.json](docs/api/operator.openapi.json)) | The portal (`/api/v1/...`) |

## Documentation

- [docs/system.md](docs/system.md): the fbmcp system seen from fbmcp-c; the whole system is in daph's docs/system.md.
- [docs/architecture.md](docs/architecture.md): projects, components and how a request is handled.
- [docs/data-flow.md](docs/data-flow.md): one log line from the agent to a chart.
- [docs/database.md](docs/database.md): tables, the segment store, append-only tables.
- [docs/segment-format.md](docs/segment-format.md): the binary format of row segments.
- [docs/deploy.md](docs/deploy.md): installing on Windows.
- Features:
  [agent API](docs/features/agent-api.md),
  [configs](docs/features/configs.md),
  [datasets](docs/features/datasets.md),
  [work and leases](docs/features/work-and-leases.md),
  [runs](docs/features/runs.md),
  [audit](docs/features/audit.md),
  [ingest](docs/features/ingest.md),
  [row queries](docs/features/row-queries.md),
  [summaries](docs/features/summaries.md),
  [categories](docs/features/categories.md),
  [live updates](docs/features/live-updates.md),
  [auth](docs/features/auth.md),
  [retention](docs/features/retention.md),
  [operator API](docs/features/operator-api.md),
  [dashboards](docs/features/dashboards.md),
  [workflow groups](docs/features/workflow-groups.md), [saved filters](docs/features/saved-filters.md),
  [rules](docs/features/rules.md),
  [reports](docs/features/reports.md),
  [sandbox](docs/features/sandbox.md),
  [portal usage](docs/features/usage.md),
  [licensing](docs/features/licensing.md).
- Performance:
  [segment storage](docs/performance/segment-storage.md),
  [ingest path](docs/performance/ingest-path.md),
  [chart rollups](docs/performance/chart-rollups.md),
  [row search](docs/performance/row-search.md),
  [control plane](docs/performance/control-plane.md),
  [benchmarks](docs/performance/benchmarks.md).
