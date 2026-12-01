<!-- Copyright (c) 2026 Ioannis Brant-Ioannidis -->
<!-- SPDX-License-Identifier: MIT -->

# AGENTS.md

Rules for humans and coding agents working on fbmcp-c.

## What this is

fbmcp-c is the remote API of fbmcp-w agents and the backend of the fbmcp portal (Angular, built separately).
It is ASP.NET Core on .NET 10, with EF Core (code-first) and PostgreSQL 17+ with pgvector, and runs as a
Windows service. The design and every decision are in [docs/plan.md](docs/plan.md). Read it before changing behavior.

## Build and test

```sh
dotnet build
dotnet test                      # needs PostgreSQL with pgvector; see below
```

- The database tests create and drop their own databases (`fbmcpc_test_*`) on `FBMCPC_TEST_POSTGRES`
  (an Npgsql connection string, default `Host=localhost`). The server needs the `vector` and `pg_trgm` extensions.
- `FBMCPC_UPDATE_OPENAPI=1 dotnet test` rewrites `docs/api/*.openapi.json` after an intended API change.
- `FBMCPC_UPDATE_VECTORS=1 dotnet test` rewrites the expected values in `tests/TestData/row-hash-vectors.json`.
  Only when a hash rule changes on purpose, and then `hash_version` goes up and fbmcp-w changes too.
- Migrations: `dotnet ef migrations add <Name> --project src/Fbmcp.Api.Data -o Migrations`.

## Layout

| Path | What |
|---|---|
| `src/Fbmcp.Api.Data/` | Entities, `FbmcpDbContext` (snake_case names), migrations. `Migrations/InitialSql.cs` holds what EF Core cannot generate: the partitioned `report_rows` table and the append-only triggers. |
| `src/Fbmcp.Api.Core/` | The rules: configs and the envelope check, agents and tokens, work and leases, runs and events, ingest of rows and summaries, row hashes, the audit chain check, embeddings, search, partitions, retention. |
| `src/Fbmcp.Api/` | The host: the agent contract endpoints (`Agents/`), ingest (`Ingest/`), the operator API and SSE (`Operator/`), auth (`Auth/`), background jobs (`Jobs/`), OpenAPI (`Hosting/`). |
| `bench/Fbmcp.Api.Bench/` | Loads millions of generated rows into a throwaway database (`fbmcpc_bench`) and times the portal's queries: `dotnet run -c Release --project bench/Fbmcp.Api.Bench -- --rows 30000000 --days 30`. |
| `tests/Fbmcp.Api.Tests/` | Unit tests: hash vectors, masking, SimHash, the audit chain on a real fbmcp-w trail, the envelope. |
| `tests/Fbmcp.Api.IntegrationTests/` | Every endpoint against real PostgreSQL (`ApiFactory`), with test Keycloak tokens and a test embedder. |
| `tests/Fbmcp.Api.ContractTests/` | The served agent API against `docs/api/agent-contract.yaml`. |
| `tests/TestData/` | Data shared with fbmcp-w by copy: the row hash vectors and a real audit trail. |
| `docs/api/agent-contract.yaml` | Copy of fbmcp-w's `docs/api/openapi.yaml`. The source commit is noted at its top. |
| `docs/api/*.openapi.json` | The documents the code serves; the portal's client is generated from `operator.openapi.json`. |

## Rules

- **No code is shared with fbmcp-w (Q9).** Not by project reference, not by copying source. The contract, the row hash rules and the audit format are written down in docs/plan.md and pinned by test data copied from fbmcp-w.
- **The agent contract is fbmcp-w's.** Never change an agent path, body or status code here alone. A contract change is made in fbmcp-w first; then copy `openapi.yaml` again and let the contract tests show what to change.
- **Agent endpoints answer only the contract's codes**, plus 400 (malformed), 401 (token), 403 (wrong or disabled agent) and 404 (unknown id). fbmcp-w retries 408, 429 and 5xx: every write must be safe to receive twice.
- **An agent token is bound to one agent.** Every agent id in a path or body must be the token's agent.
- **Raw audit lines are text, never jsonb.** The chain hash is over exact bytes. `audit_entries` and `portal_actions` are append-only (database triggers); only the retention job may delete.
- **Row hashes follow docs/plan.md 1.3 exactly.** Change a rule only with a new `hash_version`, new vectors, and the same change in fbmcp-w.
- **Secrets never reach logs or portal views.** Tokens are stored as SHA-256 only and shown once. `sets` values go to the agent but are never logged, shown or written to `portal_actions`.
- **Raw SQL with `FromSql` on `work_items` selects `xmin` explicitly** (`SELECT *, xmin ...`, `RETURNING *, xmin`): `*` does not include system columns.
- **Interpolated SQL only.** Use `FromSql`/`ExecuteSql` with interpolation; raw string SQL only for identifiers built from checked values, with a comment saying why.
- **Times are UTC**, from the injected `TimeProvider`, so the tests can move time.
- **The operator API is for the portal.** Every operation has an `operationId` and a tag; lists are paged with one shape. Keep `docs/api/operator.openapi.json` current.
- Every behavior change needs a test. Bugs found in review get a regression test.
- Code style: .NET defaults, `PascalCase` for types and members, `_camelCase` for private fields, file-scoped namespaces, comments explain why rather than what. Warnings are errors.
- Git: Conventional Commits (`feat:`, `fix:`, `refactor:`, `chore:`, `test:`, `docs:`). Do not commit or create branches unless asked to.
