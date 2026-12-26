# fbmcp-c

fbmcp-c is the remote API of [fbmcp-w](../fbmcp-w) agents and the backend of the fbmcp portal ([daph](../daph)). It serves workflow configs and work items with leases, stores run events and results, matched rows as compressed segments, summaries, categories, measures and rules, and keeps an off-machine copy of every agent's audit trail with its hash chain checked.

ASP.NET Core on .NET 10, EF Core, PostgreSQL 17+. Portal tokens and roles come from [fbmcp-a](../fbmcp-a). It runs as a Windows service.

**In the system:** it is the only server. fbmcp-w agents call it; daph reads and writes through it ([docs/system.md](docs/system.md)).

## Build, test, run

```sh
dotnet build src/Fbmcp.Api
dotnet test tests/Fbmcp.Api.Tests tests/Fbmcp.Api.IntegrationTests tests/Fbmcp.Api.ContractTests
dotnet run --project src/Fbmcp.Api
```

- The build needs fbmcp-a's client library from `../fbmcp-a`.
- The tests need PostgreSQL; they manage their own databases on `FBMCPC_TEST_POSTGRES` (default `Host=localhost`).
- The host needs the system `libzstd`.
- `FBMCPC_UPDATE_OPENAPI=1 dotnet test` refreshes the committed OpenAPI documents.

## APIs

| Document | For |
|---|---|
| `/openapi/agent.json` ([copy](docs/api/agent.openapi.json)) | fbmcp-w agents; follows [the contract](docs/api/agent-contract.yaml) |
| `/openapi/ingest.json` ([copy](docs/api/ingest.openapi.json)) | Rows, summaries, categories, measures, rules and run results |
| `/openapi/operator.json` ([copy](docs/api/operator.openapi.json)) | The portal (`/api/v1/...`) |

## Documentation

- [system](docs/system.md), [architecture](docs/architecture.md), [data flow](docs/data-flow.md), [database](docs/database.md), [segment format](docs/segment-format.md), [deploy](docs/deploy.md)
- Features:
  [agent API](docs/features/agent-api.md),
  [configs](docs/features/configs.md),
  [datasets](docs/features/datasets.md),
  [sources](docs/features/sources.md),
  [work and leases](docs/features/work-and-leases.md),
  [runs](docs/features/runs.md),
  [audit](docs/features/audit.md),
  [ingest](docs/features/ingest.md),
  [row queries](docs/features/row-queries.md),
  [summaries](docs/features/summaries.md),
  [categories](docs/features/categories.md),
  [measures](docs/features/measures.md),
  [rules](docs/features/rules.md),
  [reports](docs/features/reports.md),
  [live updates](docs/features/live-updates.md),
  [auth](docs/features/auth.md),
  [retention](docs/features/retention.md),
  [operator API](docs/features/operator-api.md),
  [dashboards](docs/features/dashboards.md),
  [report documents](docs/features/report-documents.md),
  [automatic reports](docs/features/automatic-reports.md),
  [homes](docs/features/homes.md),
  [assistant prompts and ratings](docs/features/assistant.md),
  [workflow groups](docs/features/workflow-groups.md),
  [saved filters](docs/features/saved-filters.md),
  [sandbox](docs/features/sandbox.md),
  [usage](docs/features/usage.md),
  [licensing](docs/features/licensing.md)
- Performance:
  [segment storage](docs/performance/segment-storage.md),
  [ingest path](docs/performance/ingest-path.md),
  [chart rollups](docs/performance/chart-rollups.md),
  [row search](docs/performance/row-search.md),
  [control plane](docs/performance/control-plane.md),
  [benchmarks](docs/performance/benchmarks.md)
