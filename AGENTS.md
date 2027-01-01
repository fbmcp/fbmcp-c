# Agent Guidelines for `fbmcp-c`

These rules are mandatory for all coding and documentation agents working in this repository.

## Documentation Rules

1. **Code is the sole source of truth.** Verify every route, table, configuration key, background job, and behavior directly in `src/`, `tests/`, `scripts/`, `tools/`, `bench/`, `Directory.Build.props`, and `global.json` before writing or editing documentation.
2. **Document only implemented behavior.** Never write roadmaps, speculative designs, or placeholders. Do not include words or phrases such as `TODO`, `TBD`, `FIXME`, `planned`, `future`, `coming soon`, or `left for later`.
3. **Keep `README.md` flat and starter-friendly.** Put only the project overview, prerequisites, build/test/run commands, and a link to `index.md` in `README.md`. Detailed design and feature reference belong under `docs/`.
4. **Keep `index.md` synchronized.** Every markdown document in the repository (`README.md`, `AGENTS.md`, `docs/architecture.md`, `docs/system-architecture.md`, and every file under `docs/features/`) must appear in `index.md` with a relative link and a one-sentence description. Update `index.md` in the same change whenever you add, rename, or remove a document.
5. **Preserve non-markdown contract artifacts in `docs/api/`.** `docs/api/agent-contract.yaml`, `docs/api/agent.openapi.json`, `docs/api/ingest.openapi.json`, and `docs/api/operator.openapi.json` are consumed by `Fbmcp.Api.ContractTests`, `Fbmcp.Api.IntegrationTests`, and CI packaging. Regenerate OpenAPI JSON snapshots with `FBMCPC_UPDATE_OPENAPI=1` when endpoints change.
6. **Writing style.** Use direct, technical, plain English. Avoid marketing language and rhetorical padding such as "not only ... but also ...", "seamlessly", "leverages", or "empowers".
7. **No documents in code comments.** Never name, link to, or cite a documentation file (`*.md`) in a code comment, docstring, or configuration-file comment. Write the reason in the comment itself. When you edit a comment that names one, remove the reference. Files the program reads or packages at run time are not documentation files.

## Repository Layout

- `fbmcp-c.slnx` — Solution file (.NET 10, `TreatWarningsAsErrors=true`, `Nullable=enable`, `AnalysisLevel=latest-recommended`)
- `Directory.Build.props` — Shared MSBuild properties (`Version=4.1.0`, `AspNetPatch=10.0.15`, `FbmcpARoot=../fbmcp-a`, integrity compiler-visible properties)
- `Directory.Build.targets` — Limits the .NET platform check (CA1416) to Linux and macOS
- `src/Fbmcp.Api` — ASP.NET Core host, endpoints, middleware, auth handlers, licensing middleware, OpenAPI setup, and background `HostedService` jobs
- `src/Fbmcp.Api.Core` — Domain services, segment codec, query engine, alerting state machine, auto-reports, dedupe, homes matching, redaction, tracing, topology/RCA, sandbox, and licensing/integrity verification
- `src/Fbmcp.Api.Data` — EF Core `FbmcpDbContext`, entity definitions, and PostgreSQL migrations (including raw SQL for partitioned tables, rollups, and append-only triggers)
  - Every table needs a rule in `src/Fbmcp.Api.Core/DatabaseRules.cs`: `Owned` when its rows belong to users, otherwise `Common` with only the rights each account uses. `DatabaseRulesTests` lists the files that may ask for the workers' account.
- `src/Fbmcp.Api.Integrity.Generators` — Roslyn incremental source generator and analyzer for build-time key vault masking and integrity enforcement
- `tests/Fbmcp.Api.Tests` — Unit tests
- `tests/Fbmcp.Api.IntegrationTests` — End-to-end API and PostgreSQL integration tests (including OpenAPI snapshot verification)
- `tests/Fbmcp.Api.ContractTests` — Verification of the agent API against `docs/api/agent-contract.yaml`
- `tests/FakeFbmcpW` — Test harness simulating `fbmcp-w`
- `bench/Fbmcp.Api.Bench` — Query benchmark runner against PostgreSQL
- `tools/IlHardenTool` — Post-publish IL hardening tool invoked by `scripts/harden.mjs`
- `tools/PlaceLists` — OpenStreetMap Overpass CLI that updates `src/Fbmcp.Api.Core/Homes/Places/*.json`
- `scripts/` — `fetch-fbmcp-w.sh`, `harden.mjs`, `verify-dist.mjs`

## Format and Lint

- Run `scripts/lint.sh --fix` after every change; `scripts/lint.sh` must pass. The release pipeline runs it as the `lint` job, and `.githooks/pre-commit` runs it before a commit in clones where `git config core.hooksPath .githooks` is set.
- The same `scripts/lint.sh` is used in every repository of the suite, with fixed tool versions. It skips vendored and generated files.
- Run `scripts/scan.sh` before a release and after changing packages; it needs Docker and `uv`. It looks for secrets, packages with known weaknesses, and dangerous code. `.github/workflows/security.yml` runs it on pull requests, on `main`, every week and in the release pipeline. An exception (`.gitleaks.toml`, or a `nosemgrep` comment on the line) says why.

## Build and Verification Commands

```bash
# Build
dotnet build fbmcp-c.slnx -c Release

# Run unit tests (no database required)
dotnet test tests/Fbmcp.Api.Tests -c Release

# Run full test suite (requires PostgreSQL 17)
FBMCPC_TEST_POSTGRES="Host=localhost;Username=postgres;Password=postgres" \
  dotnet test fbmcp-c.slnx -c Release --no-build

# Regenerate OpenAPI snapshots after route or DTO changes
FBMCPC_UPDATE_OPENAPI=1 \
  FBMCPC_TEST_POSTGRES="Host=localhost;Username=postgres;Password=postgres" \
  dotnet test tests/Fbmcp.Api.IntegrationTests --filter OpenApiTests
```
