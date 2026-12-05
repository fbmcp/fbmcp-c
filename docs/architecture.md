# Architecture

fbmcp-c is one ASP.NET Core host (.NET 10) in front of one PostgreSQL database. It serves three APIs, two event streams and two background jobs. It runs as a Windows service, and also on macOS and Linux for development.

## Projects

| Project | Depends on | Holds |
|---|---|---|
| `src/Fbmcp.Api` | Core, Data | The host: endpoints, auth, OpenAPI, SSE, jobs, Windows service setup. |
| `src/Fbmcp.Api.Core` | Data | The rules, as services that can be tested without HTTP. |
| `src/Fbmcp.Api.Data` | — | EF Core entities, `FbmcpDbContext`, migrations and the raw SQL EF Core cannot generate. |
| `bench/Fbmcp.Api.Bench` | Core, Data | A load-and-time benchmark (see [performance/benchmarks.md](performance/benchmarks.md)). |
| `tests/Fbmcp.Api.Tests` | Core | Unit tests: the audit chain on a real fbmcp-w trail, the envelope, ETags, ULIDs, histogram widths, partition names. |
| `tests/Fbmcp.Api.IntegrationTests` | Api | Every endpoint against a real PostgreSQL, through `WebApplicationFactory`. |
| `tests/Fbmcp.Api.ContractTests` | Api | The served agent API against `docs/api/agent-contract.yaml`. |

`Directory.Build.props` sets nullable, latest analyzers and warnings as errors for every project.

## Components

```
                         Fbmcp.Api (host)                          Fbmcp.Api.Core (rules)
  fbmcp-w ──► Agents/AgentEndpoints ─────────────┬──► ConfigService, AgentRegistry, WorkService,
  fbmcp-w ──► Ingest/IngestEndpoints ────────────┤    RunService, AuditChainService, IngestService
  daph ─────► Operator/*Endpoints, StreamEndpoints┤──► RowSearchService, RowHistogramService,
                Auth/AgentTokenHandler           │    RowSeriesService, SummaryQueries
                Auth/KeycloakSetup               │    Segments/* (format, builder, catalog, store)
                Jobs/LeaseExpiryJob              └──► Maintenance/PartitionService, RetentionService
                Jobs/MaintenanceJob                             │
                                                                ▼
                                                   Fbmcp.Api.Data ──► PostgreSQL
```

### Host (`src/Fbmcp.Api`)

- `Program.cs` wires everything. It registers services, the two auth schemes, four policies, CORS for `/api/v1` only, health checks, OpenAPI, and the optional portal files (`src/Fbmcp.Api/Program.cs:113`).
- `Agents/` maps the nine contract calls on their exact paths (`AgentEndpoints.cs:32`).
- `Ingest/` maps `/ingest/rows`, `/ingest/summaries`, `/ingest/categories`, `/ingest/rules` and `/ingest/segments` (`IngestEndpoints.cs:28`).
- `Operator/` maps `/api/v1/...`: workflows and work, runs, rows, summaries, categories and rules, agents, credentials, audit, activity, and the SSE streams. `ChartCache.cs` caches chart answers.
- `Auth/` holds the agent token handler and the Keycloak JWT setup.
- `Jobs/` holds the two `BackgroundService`s: lease expiry (every 10 s) and maintenance (statistics and retention, at start and then every 24 h).
- `Hosting/` holds the OpenAPI documents and the database health check.

Endpoints are thin. They check the caller and the input shape, call one service, and map its outcome to a status code.

### Rules (`src/Fbmcp.Api.Core`)

| Folder | Responsibility |
|---|---|
| `Configs/` | Workflow config revisions, ETags, and the envelope check ([features/configs.md](features/configs.md)). |
| `Agents/` | Registration with the session rule; agent tokens ([features/auth.md](features/auth.md)). |
| `Work/` | Work items, long-poll, claim, lease renewal, expiry ([features/work-and-leases.md](features/work-and-leases.md)). |
| `Runs/` | Run events, `run.result`, summary, category and rule summary rows ([features/runs.md](features/runs.md)). |
| `Ingest/` | Rows, summaries and categories from agents ([features/ingest.md](features/ingest.md)). |
| `Segments/` | The segment format, its builder, the source and partition catalog, the COPY writer ([segment-format.md](segment-format.md)). |
| `Rules/` | The duration sketch, rule summary input, rule queries ([features/rules.md](features/rules.md)). |
| `Search/` | Row pages, histograms, value series, summary and category totals ([features/row-queries.md](features/row-queries.md), [features/summaries.md](features/summaries.md), [features/categories.md](features/categories.md)). |
| `Audit/` | The audit chain check ([features/audit.md](features/audit.md)). |
| `Maintenance/` | Partitions and retention ([features/retention.md](features/retention.md)). |
| `Json/` | Canonical JSON (sorted keys, compact), used by the audit chain and summary keys. |
| `Portal/` | The append-only log of what portal users changed. |

Every service takes the injected `TimeProvider`, so tests can move time. All times are UTC.

### Data (`src/Fbmcp.Api.Data`)

EF Core maps the ordinary tables. Two migrations exist: `Initial` and `Segments`. Raw SQL covers what EF Core cannot express: the append-only triggers (`Migrations/InitialSql.cs:47`) and the segment store (`Migrations/SegmentsSql.cs`). See [database.md](database.md).

## How a request is handled

1. Kestrel accepts it (body limit 32 MB, `Program.cs:42`). A compressed body is decompressed by `UseRequestDecompression`.
2. The endpoint group's policy picks the auth scheme: agent token for agent and ingest paths, Keycloak JWT for `/api/v1`. Neither is accepted on the other's paths.
3. The endpoint validates the input and calls a Core service in a DI scope.
4. The service works in one database transaction, with row locks where two callers could race.
5. Errors are RFC 7807 problem details.

## Settings

All settings are in `src/Fbmcp.Api/appsettings.json`; `appsettings.Local.json` next to it overrides them. Sections: `ConnectionStrings:Database`, `Database:MigrateOnStartup`, `Keycloak`, `Cors:Origins`, `Portal:Path`, `Agents`, `Work`, `Configs`, `Retention`, `Ingest:Writers` (`src/Fbmcp.Api.Core/Options.cs`), and `License` ([features/licensing.md](features/licensing.md)). When it runs as a Windows service, settings are read next to the program, not from `System32` (`Program.cs:29`).

See [system.md](system.md) for the system around it and [deploy.md](deploy.md) for installing it.
