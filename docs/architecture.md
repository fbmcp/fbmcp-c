# Architecture

fbmcp-c is one ASP.NET Core host (.NET 10) in front of one PostgreSQL database. It serves three APIs (agent, ingest,
operator), two event streams and three background jobs, and can run fbmcp-w as a sandbox. It runs as a Windows
service, and also on macOS, Linux and in Docker.
For the system around it see [system.md](system.md).

## Context

```mermaid
flowchart LR
  w["fbmcp-w agents"]
  daph["daph (browser)"]
  ai["fbmcp-query, fbmcp-admin,<br/>fbmcp-assist (fbmcp-ai)"]
  a["fbmcp-a<br/>Keycloak integration"]
  subgraph host["fbmcp-c host (src/Fbmcp.Api)"]
    agentapi["Agent API<br/>/workflows, /agents, /work,<br/>/runs, /audit"]
    ingest["Ingest API<br/>/ingest/rows, summaries,<br/>categories, measures, rules,<br/>segments, snapshots, runs"]
    op["Operator API /api/v1<br/>+ SSE /api/v1/stream"]
    files["Portal files<br/>(Portal:Path, optional)"]
  end
  pg[("PostgreSQL 17")]
  sbx["fbmcp-w binary<br/>(sandbox, optional)"]
  lic[("fbmcp-c.lic, daph.lic<br/>License:Dir")]

  w -- "agent token" --> agentapi
  w -- "agent token, zstd / JSON" --> ingest
  daph -- "user token, checked by fbmcp-a" --> op
  op -- "SSE" --> daph
  ai -- "exchanged token, checked by fbmcp-a" --> op
  daph -. "GET static files" .-> files
  op -. "/internal/v1 (user and roles)" .-> a
  host --> pg
  op -- "child process per sandbox run" --> sbx
  host --> lic
```

- Agents use tokens issued by fbmcp-c. People and fbmcp-ai use Keycloak tokens, checked by fbmcp-a. Neither is
  accepted on the other's paths.
- fbmcp-c never calls an agent. Agents poll.

## Projects

| Project | Depends on | Holds |
|---|---|---|
| `src/Fbmcp.Api` | Core, Data | The host: endpoints, auth, OpenAPI, SSE, jobs, license enforcement, Windows service setup. |
| `src/Fbmcp.Api.Core` | Data | The rules, as services that can be tested without HTTP. |
| `src/Fbmcp.Api.Data` | — | EF Core entities, `FbmcpDbContext`, migrations and the raw SQL EF Core cannot generate. |
| `bench/Fbmcp.Api.Bench` | Core, Data | A load-and-time benchmark (see [performance/benchmarks.md](performance/benchmarks.md)). |
| `tests/Fbmcp.Api.Tests` | Core | Unit tests: the audit chain on a real fbmcp-w trail, the envelope, ETags, ULIDs, histogram widths, partition names, tile specs. |
| `tests/Fbmcp.Api.IntegrationTests` | Api | Every endpoint against a real PostgreSQL, through `WebApplicationFactory`. |
| `tests/Fbmcp.Api.ContractTests` | Api | The served agent API against `docs/api/agent-contract.yaml`. |
| `tests/FakeFbmcpW` | — | A stand-in fbmcp-w for the sandbox tests. |

`Directory.Build.props` sets nullable, latest analyzers and warnings as errors for every project.

```mermaid
flowchart BT
  data["Fbmcp.Api.Data"]
  core["Fbmcp.Api.Core"] --> data
  api["Fbmcp.Api"] --> core
  api --> data
  bench["bench/Fbmcp.Api.Bench"] --> core
  bench --> data
  unit["tests/Fbmcp.Api.Tests"] --> core
  integ["tests/Fbmcp.Api.IntegrationTests"] --> api
  contract["tests/Fbmcp.Api.ContractTests"] --> api
```

## Components

Arrows point from the caller to what it uses. Endpoints are thin: they check the caller and the input shape, call one
service, and map its outcome to a status code.

```mermaid
flowchart LR
  subgraph api["Fbmcp.Api (host)"]
    direction TB
    prog["Program.cs<br/>DI, auth schemes, policies,<br/>CORS, middleware, routes"]
    agentsE["Agents/AgentEndpoints"]
    ingestE["Ingest/IngestEndpoints"]
    wfE["Operator/WorkflowAndWorkEndpoints"]
    dataE["Operator/DataEndpoints + ChartCache"]
    adminE["Operator/AdminEndpoints"]
    streamE["Operator/StreamEndpoints (SSE)"]
    dashE["Operator/DashboardEndpoints"]
    grpE["Operator/WorkflowGroupEndpoints"]
    useE["Operator/UsageEndpoints"]
    sbxE["Operator/SandboxEndpoints"]
    licE["Licensing/LicenseEndpoints<br/>+ LicenseEnforcement (402)"]
    auth["Auth/AgentTokenHandler<br/>+ fbmcp-a's client"]
    jobs["Jobs: LeaseExpiryJob,<br/>MaintenanceJob, LicenseRefreshJob"]
  end

  subgraph core["Fbmcp.Api.Core (rules)"]
    direction TB
    configs["Configs/<br/>ConfigService, ConfigEnvelope, WorkflowViews"]
    agents["Agents/<br/>AgentRegistry, CredentialService"]
    work["Work/WorkService"]
    runs["Runs/RunService, RunStore"]
    ingestS["Ingest/IngestService"]
    segs["Segments/<br/>format, builder, catalog, store, zstd"]
    search["Search/<br/>rows, histogram, series, attrs,<br/>summaries, categories, overview"]
    reports["Reports/<br/>date-range reports"]
    rules["Rules/<br/>RuleQueries, RuleSketch"]
    dash["Dashboards/<br/>DashboardService, TileSpec"]
    groups["WorkflowGroups/"]
    audit["Audit/AuditChainService"]
    portal["Portal/<br/>PortalActionLog, UsageService"]
    sandbox["Sandbox/SandboxService"]
    licS["Licensing/<br/>LicenseService, verifier, keys"]
    maint["Maintenance/<br/>PartitionService, RetentionService"]
    json["Json/CanonicalJson"]
  end

  data["Fbmcp.Api.Data<br/>FbmcpDbContext, Entities,<br/>Migrations + raw SQL"]
  pg[("PostgreSQL")]

  prog --> auth
  agentsE --> configs & agents & work & runs & audit
  ingestE --> ingestS --> segs
  ingestS --> runs
  wfE --> configs & work & runs
  dataE --> search & rules & reports
  reports --> search & rules
  search --> segs
  adminE --> agents & audit & portal
  streamE --> work & runs
  dashE --> dash
  grpE --> groups
  useE --> portal
  sbxE --> sandbox
  licE --> licS
  jobs --> work & maint & licS
  audit --> json
  core --> data --> pg
```

### Host (`src/Fbmcp.Api`)

- `Program.cs` wires everything. It registers services, the two auth schemes, four policies (`Agent`, `Viewer`,
  `Operator`, `Admin`, `src/Fbmcp.Api/Program.cs:108`), CORS for `/api/v1` only, health checks, OpenAPI, license
  enforcement, and the optional portal files (`src/Fbmcp.Api/Program.cs:133`).
- `Agents/` maps the nine contract calls on their exact paths (`src/Fbmcp.Api/Agents/AgentEndpoints.cs:36`).
- `Ingest/` maps `/ingest/rows`, `/ingest/summaries`, `/ingest/categories`, `/ingest/measures`, `/ingest/rules`, `/ingest/segments`, `/ingest/snapshots` and `/ingest/runs`
  (`src/Fbmcp.Api/Ingest/IngestEndpoints.cs:32`).
- `Operator/` maps `/api/v1/...` (`src/Fbmcp.Api/Program.cs:155`): workflows and work, runs, rows, summaries,
  categories and rules, agents, credentials, audit, activity, dashboards, workflow groups, usage, the sandbox and the
  SSE streams. `ChartCache.cs` caches chart answers.
- `Licensing/` maps the license endpoints and the middleware that answers 402 while fbmcp-c's license is unusable.
- `Auth/` holds the agent token handler; portal tokens and roles come from fbmcp-a's client library.
- `Jobs/` holds the `BackgroundService`s (`src/Fbmcp.Api/Program.cs:97`): lease expiry (every
  `Work:ExpiryCheckSeconds`), maintenance (statistics and retention, at start and then every `Retention:IntervalHours`)
  and the license refresh.
- `Hosting/` holds the OpenAPI documents, the database health check, the per-user rate limit of `/api/v1`
  (`ApiRateLimit.cs`), the security event log (`SecurityEvents.cs`) and the trusted-proxy headers (`ProxyHeaders.cs`).

### Rules (`src/Fbmcp.Api.Core`)

| Folder | Responsibility |
|---|---|
| `Configs/` | Workflow config revisions, ETags, the envelope check, and the check of a workflow's views with the tile rules ([features/configs.md](features/configs.md)). |
| `Agents/` | Registration with the session rule; agent tokens and credentials ([features/auth.md](features/auth.md)). |
| `Work/` | Work items, long-poll, claim, lease renewal, expiry ([features/work-and-leases.md](features/work-and-leases.md)). |
| `Runs/` | Run events, `run.result`, summary, category and rule summary rows, snapshot commits ([features/runs.md](features/runs.md)). |
| `Measures/` | Dataset measures: the value sketch, ingest rows, their queries, what changed since the last export (`MeasureChanges.cs`, from `snapshot_digests`), and workflows joined by subject (`SubjectJoin.cs`) ([features/measures.md](features/measures.md)). |
| `Ingest/` | Rows, summaries, categories and rules from agents ([features/ingest.md](features/ingest.md)). |
| `Segments/` | The segment format, its builder, the source and partition catalog, the COPY writer ([segment-format.md](segment-format.md)). |
| `Rules/` | The duration sketch, rule summary input, rule queries ([features/rules.md](features/rules.md)). |
| `Search/` | Row pages, histograms, value series, attributes, summary, category and overview totals ([features/row-queries.md](features/row-queries.md), [features/summaries.md](features/summaries.md), [features/categories.md](features/categories.md)). |
| `Reports/` | Date-range reports from summaries, categories and rule summaries: periods, issues, terminals, chart facts ([features/reports.md](features/reports.md)). |
| `Dashboards/` | Dashboards, shares, folders, and the tile spec check ([features/dashboards.md](features/dashboards.md)). |
| `SavedFilters/` | Each user's saved filters for the portal's top bar ([features/saved-filters.md](features/saved-filters.md)). |
| `WorkflowGroups/` | Each user's named workflow groups ([features/workflow-groups.md](features/workflow-groups.md)). |
| `Audit/` | The audit chain check ([features/audit.md](features/audit.md)). |
| `Portal/` | The append-only log of what portal users changed, and usage events ([features/usage.md](features/usage.md)). |
| `Sandbox/` | Runs the fbmcp-w binary on a sample, in a folder of its own, with limits ([features/sandbox.md](features/sandbox.md)). |
| `Licensing/` | FBM1 verification for fbmcp-c's and daph's licenses ([features/licensing.md](features/licensing.md)). |
| `Maintenance/` | Partitions and retention ([features/retention.md](features/retention.md)). |
| `Json/` | Canonical JSON (sorted keys, compact), used by the audit chain and summary keys. |

Every service takes the injected `TimeProvider`, so tests can move time. All times are UTC.

### Data (`src/Fbmcp.Api.Data`)

EF Core maps the ordinary tables (`src/Fbmcp.Api.Data/Entities.cs`). Migrations live in `Migrations/`, one per change,
starting with `Initial` and `Segments`. Raw SQL covers what EF Core cannot express: the append-only triggers
(`Migrations/InitialSql.cs`), the segment store (`Migrations/SegmentsSql.cs`) and the rule tables
(`Migrations/RulesSql.cs`). See [database.md](database.md).

The main entities and how they relate, by their id columns. Users are not accounts here: their ids are Keycloak subjects. A dashboard share keeps the user's name (`user_name`) so the dialog lists it without asking fbmcp-a. Matched rows sent as segments live in the segment store (raw SQL), not in an entity.

```mermaid
erDiagram
  Workflow ||--o{ WorkflowRevision : "has revisions"
  Workflow ||--o{ WorkItem : "is run by"
  Agent ||--o{ AgentCredential : "has"
  WorkItem ||--o{ Run : "has"
  Agent ||--o{ Run : "runs"
  Run ||--o{ RunEvent : "reports"
  Run ||--o{ ReportRow : "ingests rows (JSON)"
  Run ||--o{ RunSummary : "ingests"
  Run ||--o{ RunCategory : "ingests"
  Run ||--o{ RunRuleSummary : "ingests"
  Agent ||--o| AuditChain : "has a chain state"
  Agent ||--o{ AuditEntryCopy : "ships"
  Dashboard ||--o{ DashboardShare : "is shared by"
  PortalAction ||--o{ UsageEvent : "records"
```

## How a request is handled

```mermaid
sequenceDiagram
  autonumber
  participant X as Caller
  participant K as Kestrel + middleware
  participant P as Policy / auth scheme
  participant E as Endpoint
  participant S as Core service
  participant DB as PostgreSQL

  X->>K: HTTPS request (body ≤ 32 MB)
  K->>K: decompress, CORS for /api/v1
  K->>K: license enforcement (402 when unusable)
  K->>P: agent token on agent/ingest paths, fbmcp-a-checked token on /api/v1
  P-->>X: 401 / 403 when wrong
  P->>E: authorized
  E->>E: check input shape
  E->>S: one call in a DI scope
  S->>DB: one transaction, row locks where callers race
  DB-->>S: rows
  S-->>E: outcome
  E-->>X: JSON, or RFC 7807 problem details
```

1. Kestrel accepts it (body limit 32 MB, `src/Fbmcp.Api/Program.cs:44`). A compressed body is decompressed by
   `UseRequestDecompression` (`src/Fbmcp.Api/Program.cs:143`).
2. The endpoint group's policy picks the auth scheme: agent token for agent and ingest paths, the fbmcp-a-checked
   token for `/api/v1`. Neither is accepted on the other's paths.
3. The endpoint validates the input and calls a Core service in a DI scope.
4. The service works in one database transaction, with row locks where two callers could race.
5. Errors are RFC 7807 problem details.

## Work item states

```mermaid
stateDiagram-v2
  [*] --> pending: POST /api/v1/work
  pending --> claimed: agent claims (lease)
  pending --> cancelled: cancel
  claimed --> finished: run.result
  claimed --> claimed: cancel sets cancel_requested,<br/>the agent stops at its next renew
  claimed --> pending: lease expired
  claimed --> abandoned: lease expired at max attempts
  finished --> [*]
  cancelled --> [*]
  abandoned --> [*]
```

Retry copies an `abandoned` or `cancelled` item into a new `pending` item. Details:
[features/work-and-leases.md](features/work-and-leases.md).

## Settings

All settings are in `src/Fbmcp.Api/appsettings.json`; `appsettings.Local.json` next to it overrides them. Sections:
`ConnectionStrings:Database`, `Database:MigrateOnStartup`, `Auth`, `Cors:Origins`, `Portal:Path`, `Agents`,
`Work`, `Configs`, `Retention`, `RateLimit:ApiPerMinute`, `ForwardedHeaders:KnownProxies`, `Ingest:Writers` (`src/Fbmcp.Api.Core/Options.cs`), `Sandbox`
([features/sandbox.md](features/sandbox.md)) and `License` ([features/licensing.md](features/licensing.md)). When it
runs as a Windows service, settings are read next to the program, not from `System32` (`src/Fbmcp.Api/Program.cs:35`).

See [system.md](system.md) for the system around it and [deploy.md](deploy.md) for installing it.
