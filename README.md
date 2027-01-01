# fbmcp-c

`fbmcp-c` is the central control plane and ingestion/analytics API of the `fbmcp-suite` platform (version `4.1.0`, .NET 10, PostgreSQL 17).

It stores workflow configurations, dispatches work to `fbmcp-w` agents, ingests compressed row segments and pre-aggregated summaries, runs background evaluation and maintenance jobs, and serves the operator API consumed by `daph` and the MCP servers.

Full documentation map: [index.md](./index.md)

## Prerequisites

- .NET SDK `10.0.100` or later (`global.json` rolls forward on `latestFeature`)
- PostgreSQL 17 (with the `pg_trgm` extension available)
- Sibling checkout of `fbmcp-a` at `../fbmcp-a` (or MSBuild property `FbmcpARoot` pointing to it) for `Fbmcp.Auth.Client`
- Optional: `fbmcp-w` binary and licenses for the workflow sandbox and portal file upload ingestion (`scripts/fetch-fbmcp-w.sh`)

## Build, Test, and Run

Build the solution:

```bash
dotnet build fbmcp-c.slnx -c Release
```

Run tests against a PostgreSQL 17 instance:

```bash
FBMCPC_TEST_POSTGRES="Host=localhost;Username=postgres;Password=postgres" \
  dotnet test fbmcp-c.slnx -c Release --no-build
```

Run the API locally (configured via `src/Fbmcp.Api/appsettings.json`, `appsettings.Local.json`, or environment variables). It needs its certificate, made by `scripts/service-certificates.sh` in `fbmcp-docker`:

```bash
# ACTIVITY_SEAL_KEY: 32 characters or more, the same at every start. With another one, the record of staff actions counts as changed.
# After each update: the tables and row rules, as the owner of the database. The accounts fbmcpc_app and fbmcpc_worker must exist.
ConnectionStrings__Migrations="Host=localhost;Database=fbmcpc;Username=postgres;Password=postgres" dotnet run --project src/Fbmcp.Api -- migrate
Service__Certificates=/path/to/certificates/fbmcp-c Activity__SealKey="$ACTIVITY_SEAL_KEY" dotnet run --project src/Fbmcp.Api
```

Update committed OpenAPI snapshots in `docs/api/` when HTTP contracts change:

```bash
FBMCPC_UPDATE_OPENAPI=1 \
  FBMCPC_TEST_POSTGRES="Host=localhost;Username=postgres;Password=postgres" \
  dotnet test tests/Fbmcp.Api.IntegrationTests --filter OpenApiTests
```

Run the query benchmark harness against a throwaway `fbmcpc_bench` database:

```bash
dotnet run -c Release --project bench/Fbmcp.Api.Bench -- --rows 10000000 --days 90
```

## Format and Lint

```bash
scripts/lint.sh                        # check every source file (needs uv)
scripts/lint.sh --fix                  # fix what the tools can fix
git config core.hooksPath .githooks    # once per clone: run the check before every commit
```

## Documentation

See [index.md](./index.md) for the complete map of architecture, system topology, and feature documentation.
