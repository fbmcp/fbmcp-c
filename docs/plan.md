# fbmcp-c: analysis and plan

Status: phases 0-10 are built and tested on macOS ARM64 with PostgreSQL 18 and pgvector 0.8 (section 9), and a real `fbmcp serve` ran end to end against fbmcp-c. Windows is not verified yet: the CI job `windows` checks it once the code is on GitHub. All questions are decided (section 2).

fbmcp-c is the remote API that fbmcp-w agents talk to, and the backend of a web portal. It is built in C# (.NET 10), with ASP.NET Core, EF Core (code-first) and PostgreSQL. It runs on Windows (Q8).

The agent contract is fixed by fbmcp-w: `../fbmcp-w/docs/api/openapi.yaml`. fbmcp-c keeps its own copy of it (`docs/api/agent-contract.yaml`) and shares no code with fbmcp-w (Q9).

---

## 1. What fbmcp-w expects

fbmcp-w only makes outbound calls. The API never calls an agent. Everything an agent does goes through these nine calls:

| Call | What the API must do |
|---|---|
| `GET /workflows/{id}/config` | Return the latest revision with an `ETag` header. 404 when there is none. |
| `GET /workflows/{id}/config/{revision}` | Return one exact revision. 404 when it does not exist. |
| `PUT /workflows/{id}/config` | Store a new revision. `If-Match` must equal the current ETag; `If-None-Match: *` creates the first revision. Any mismatch returns 412 and changes nothing. |
| `POST /agents/{agentId}/register` | Record the agent. Return 409 when another session of the same agent id is still active. |
| `GET /agents/{agentId}/work?wait=N` | Long-poll up to `N` seconds (max 60). Return a work item (200) or nothing (204). |
| `POST /work/{workId}/claim` | Give the caller a lease. 409 when another agent holds it or it is finished. |
| `POST /work/{workId}/lease` | Renew the lease. 409 when the lease is lost. `cancelRequested: true` asks the agent to cancel. |
| `POST /runs/{runId}/events` | Store run events. `seq` makes each event idempotent. The last event is `run.result`. |
| `POST /audit/batches` | Store a copy of the agent's audit entries. Answer with `acceptedThroughSeq`. |

Auth: every call carries `Authorization: Bearer <token>` or `X-Api-Key: <token>`. The client treats 401 and 403 as an auth failure and does not retry them.

### 1.1 Client behavior that shapes the server

These come from reading fbmcp-w's client code, not only the OpenAPI file. fbmcp-c does not reference that code (Q9); these facts are written down here instead.

- **Retries.** The client retries 408, 429, 5xx and network errors, up to 4 times, and honors `Retry-After` (`fbmcp-w/src/Fbmcp.Remote/HttpRemoteApi.cs:185`). So every write must be safe to receive twice:
  - A retried `PUT` after a lost response gets 412, because the ETag already changed. The client then syncs again, which is fine.
  - A retried `claim` from the same agent must succeed again.
  - A retried `register` with the same `sessionId` must succeed.
  - Events and audit entries are keyed by `seq`, so repeats are ignored.
- **The ETag is required.** When the remote config exists but the GET has no `ETag`, the client sends `If-None-Match: *` and gets 412 forever. The ETag must be a quoted strong tag.
- **Config hashes are the client's.** fbmcp-w compares its own canonical SHA-256 hashes, not ETags. The API only stores the `hash` the agent sends. It cannot recompute it.
- **The config body may carry its own `revision` key.** The API's revision is the authority, so the API drops that key.
- **Long-poll timeout.** The client waits `100 s + wait` per attempt. Kestrel must allow at least 60 s per request.
- **Empty polls.** After a 204 the client pauses 1 s, then polls again.
- **Lease renewal** happens at a third of `leaseSeconds`. A lost lease or `cancelRequested` cancels the run.
- **Duplicate work.** The agent never runs a work id twice. When an item it already finished is offered again, it only re-sends the result.
- **Register 409 stops the agent.** There is no "unregister" call (Q10). A process that crashes and restarts within the "active" window gets 409 too. So the window is short (section 5.2).
- **Audit shipping.** The agent sends entries in seq order in batches of 500. It throws when the API accepted fewer than it sent, then retries from the accepted seq a minute later.
- **`sets` may hold secrets.** fbmcp-w audits only the names of `sets`, not their values. fbmcp-c stores the values (the operator typed them), but never logs them.

### 1.2 Rows and summaries are not in the contract

fbmcp-w hands the filtered rows to fbmdr, which writes them to the workflow's `report.reporters` (SQLite, CSV, HTTP, ...). The summary rows go to `summary.reporters`. Neither goes through the contract. The contract's `run.result` only carries counts and the summary.

fbmcp-c must store both (Q14). It does so without any change to fbmcp-w's code, through fbmdr's `http` reporter: a workflow adds one reporter to `report.reporters` and one to `summary.reporters`, both pointing at fbmcp-c's ingest endpoints (section 5.8).

What fbmcp-w puts on the rows (`fbmcp-w/src/Fbmcp.Config/Native/ReportColumns.cs`):

- **Detail rows:** `instance`, `cycle_id`, `backup_dir`, `workflow`, `workflow_revision`, `config_hash`, `run_id`, `terminal`, `archive`, `file`, `line`, `raw`, then the workflow's own fields (`ts`, `date`, `time`, attributes), only when the workflow names them.
- **Summary rows:** the run columns (`instance` to `run_id`), one column per `groupBy` key (`terminal`, `archive`, `file`, `day`, or an attribute name for `attrs.<key>`), then `matched`, `first_ts`, `last_ts`.

Facts that shape the ingest:

- **Rows also come from runs fbmcp-c did not start.** Cycles (`fbmcp serve` on its timer, `fbmcp cycle`) and `fbmcp run` use the same reporters. fbmcp-c never got a work item or a `run.result` for those. So ingest creates the run when it does not know it.
- **Summaries come two ways.** Remote work sends them in `run.result`. Cycles send no `run.result` (fbmcp-w plan 10.6), so their summaries only arrive through the summary reporter. Both ways write the same table.
- **`line` is not a unique key.** It is 0 when the parser's line numbers are off, and a nested archive can hold two files with the same path. Duplicates from retries are caught per request instead (section 5.8).
- **Volume.** fbmcp-w measured 1.4 M rows for 200 MB of logs. The rows table is partitioned by month.

### 1.3 Row hashes: a change in fbmcp-w (Q15)

Every detail row gets two hashes, computed by fbmcp-w's bridge (`fbmcp-w/src/Fbmcp.Pipeline/NdjsonRecordWriter.cs`) while it writes the record:

- **`row_hash`**: an exact fingerprint of the event. The same event always gets the same hash, whichever run, workflow, cycle or archive copy found it. Any change to the event changes it completely. Used for "seen before", finding one event across workflows, and proving a stored row was not changed.
- **`row_simhash`**: a 64-bit similarity fingerprint (SimHash). Rows with the same kind of message differ in a few bits. Used for "find similar events" without a model.

fbmcp-c also computes embeddings for meaning-based search (section 5.9). Those are made in fbmcp-c, not in fbmcp-w, so agents need no ML runtime and the model can change without touching agents.

A hash or vector is a lossy fingerprint: the row cannot be rebuilt from it. The details stay in the row's columns.

fbmcp-c shares no code with fbmcp-w (Q9). So both sides implement the rules below from this text, and both test against the same file of test vectors (`row-hash-vectors.json`, kept as data in each repo).

#### What fbmcp-w must add

Eight new standard columns on every detail row, after `raw`. Today `ts`, `date`, `time` and the attributes reach a reporter only when the workflow names them (fbmcp-w plan 10.3). fbmcp-c needs them always, to check `row_hash` and to build embeddings. They get their own names, so existing workflow fields called `ts` or `date` keep working.

| Column | fbmdr type | Value |
|---|---|---|
| `event_ts` | `int64` | `ts` in epoch nanoseconds, or null when the record has no time. |
| `event_date` | `string` | `date` (`yyyy-MM-dd`), or null. |
| `event_time` | `string` | `time` (`HH:mm:ss.fff`), or null. |
| `event_attrs` | `string` | The `attrs` object as JSON text, as the bridge writes it (after `bridge.duplicateAttributes`). |
| `inner_archive` | `string` | `source.inner`, or empty. Two files in different nested archives can share a path. |
| `row_hash` | `string` | 64 lowercase hex characters (rule below). |
| `row_simhash` | `int64` | Signed 64-bit (rule below). |
| `hash_version` | `int64` | `1`. Raised when a rule changes, so old and new hashes are never compared. |

Also in fbmcp-w: the columns go into `ReportColumns.Standard`, the bridge writes the values, its plan section 10.3 describes them, and tests check the test vectors.

#### `row_hash` (version 1)

1. Build this JSON object from the record as the bridge writes it:
   `{"attrs": {...}, "date": ..., "file": ..., "inner": ..., "line": ..., "raw": ..., "terminal": ..., "time": ..., "ts": ...}`
   - `file` is `source.path`, `inner` is `source.inner` (empty string when none), `terminal` is `source.terminal`.
   - `ts` is the integer nanoseconds or null; `date` and `time` are the strings or null; `line` is the integer.
   - `attrs` values are strings, or arrays of strings with `duplicateAttributes: array`.
   - Not included: the run columns (`instance`, `cycle_id`, `backup_dir`, `workflow`, `workflow_revision`, `config_hash`, `run_id`), the archive name, `offset`, `has_time`, `flags`.
2. Write it canonically: object keys sorted by ordinal (UTF-16 code unit) order at every level, no whitespace, nulls kept, integers without a fraction or exponent, strings escaped as System.Text.Json's `UnsafeRelaxedJsonEscaping` writes them (`"`, `\` and control characters are escaped; other characters, non-ASCII included, are written as UTF-8). These are the same rules as fbmcp-w's audit entries; the test vectors pin them.
3. `row_hash` = SHA-256 of those UTF-8 bytes, as lowercase hex.

#### `row_simhash` (version 1)

1. **Mask** `raw`: apply these .NET regular expressions (culture-invariant) in this order, each on the result of the one before, then lowercase the text (`ToLowerInvariant`):

   | # | Pattern | Placeholder |
   |---|---|---|
   | 1 | `[0-9]{4}-[0-9]{2}-[0-9]{2}[T ][0-9]{2}:[0-9]{2}:[0-9]{2}(?:[.,][0-9]+)?(?:Z\|[+-][0-9]{2}:?[0-9]{2})?` | `<ts>` |
   | 2 | `[0-9]{4}[-/][0-9]{2}[-/][0-9]{2}` | `<ts>` |
   | 3 | `[0-9]{1,2}:[0-9]{2}:[0-9]{2}(?:[.,][0-9]+)?` | `<ts>` |
   | 4 | `[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}` | `<guid>` |
   | 5 | `(?<![0-9.])(?:[0-9]{1,3}\.){3}[0-9]{1,3}(?![0-9.])` | `<ip>` |
   | 6 | `(?<![0-9A-Fa-f:])(?:[0-9A-Fa-f]{1,4}:){2,7}[0-9A-Fa-f]{1,4}(?![0-9A-Fa-f:])` | `<ip>` |
   | 7 | `0[xX][0-9A-Fa-f]+\|(?<![0-9A-Za-z])[0-9A-Fa-f]{8,}(?![0-9A-Za-z])` | `<hex>` |
   | 8 | `[0-9]+(?:\.[0-9]+)?` | `<num>` |

   The tokens of step 2 are the matches of `<(?:ts|guid|ip|hex|num)>|[\p{L}\p{N}]+`. fbmcp-c's implementation is `src/Fbmcp.Api.Core/Hashing/Masker.cs`.
2. **Tokens**: split the masked text on every character that is not a letter, digit or part of a placeholder. Drop empty tokens.
3. **Features** and their weights:
   - every token (`w:<token>`), weight 1;
   - every pair of neighboring tokens (`b:<token1> <token2>`), weight 1;
   - every attribute, masked the same way (`a:<key>=<value>`), weight 2;
   - the terminal (`t:<terminal>`), weight 2;
   - the file name without folders (`f:<name>`), weight 1.
   - Date and time are not features: time is a filter, not a likeness.
4. **Hash each feature** with XxHash64 (seed 0) of its UTF-8 bytes (`System.IO.Hashing` in .NET).
5. **Combine**: 64 counters; for each feature, add its weight to counter *i* when bit *i* of its hash is 1, subtract it when 0. Bit *i* of `row_simhash` is 1 when counter *i* is above 0.
6. A row without features gets 0.

Similar rows differ in few bits: the Hamming distance (`bit_count(a XOR b)`) is the measure.

---

## 2. Decisions

| # | Question | Decision |
|---|---|---|
| Q1 | Who creates work and edits configs on the API side? | A web portal (Angular, built later) through the operator API (section 6). |
| Q2 | How do portal users sign in? | OIDC with Keycloak (section 5.1). |
| Q3 | Agent tokens | One token per agent, bound to its agent id. |
| Q4 | Work assignment | Both: any agent that runs the workflow, or one named agent. |
| Q5 | Retention | Audit copies and run results forever, run events 90 days. All three are configurable. |
| Q6 | Check audit MACs | No. The API checks the hash chain only. |
| Q7 | Config validation | The API checks a general "envelope" of the workflow config and accepts anything inside the sections (section 5.3). |
| Q8 | Platform | Windows. fbmcp-c and fbmcp-w may run on the same machine. |
| Q9 | Code sharing with fbmcp-w | None. fbmcp-c has its own DTOs, chain check and contract copy. |
| Q10 | Unregister call | No. A short activity window is enough. |
| Q11 | Where the portal runs | Possibly on the same machine as the API. fbmcp-c can serve it, or allow its origin through CORS. |
| Q12 | Live updates in the portal | Yes, with Server-Sent Events. |
| Q13 | OpenAPI | fbmcp-c publishes OpenAPI documents, good enough to generate the Angular client from. |
| Q14 | Filtered rows and summaries | Both are stored in fbmcp-c, sent by fbmdr's `http` reporter to ingest endpoints (sections 1.2, 5.8). |
| Q15 | Row hashes and similarity | fbmcp-w adds an exact `row_hash` and a `row_simhash` to every row (section 1.3). fbmcp-c checks the hash and adds embeddings for meaning-based search (section 5.9). |

---

## 3. Architecture

```
  Angular portal ──(Keycloak JWT)──► Operator API  /api/v1/...  ─┐
                                      + SSE streams              ├─► Services ─► EF Core ─► PostgreSQL
  fbmcp-w agents ──(agent token)───► Agent API  (contract paths) ─┤
  fbmdr http reporters ─(agent token)─► Ingest API  /ingest/...  ─┘
  (inside fbmcp-w)                                                       Background jobs:
  Keycloak (OIDC) ◄── token checks (JWKS) ──                             lease expiry, retention, partitions
```

- One ASP.NET Core host serves both APIs, the SSE streams and, optionally, the portal's static files.
- The agent API keeps the exact paths of the contract. The operator API lives under `/api/v1/`.
- Endpoints are thin. The rules (claim, lease, chain checks) live in services, so they can be tested without HTTP.
- Background jobs run as `BackgroundService` in the same host. They use row locks and no shared memory, so a second instance would still be safe.

### 3.1 Running on Windows (Q8)

- fbmcp-c runs as a Windows service (`Microsoft.Extensions.Hosting.WindowsServices`, `UseWindowsService()`), on Kestrel. No IIS, so the long-poll and SSE timeouts stay under fbmcp-c's control.
- HTTPS: a certificate from the Windows certificate store, or a `.pfx` file, set in `appsettings.json`.
- PostgreSQL runs as a Windows service (the standard installer), on the same machine or elsewhere.
- Keycloak runs wherever the organization runs it. It also runs on Windows (`kc.bat`, needs Java).
- **Same machine as fbmcp-w:** no port clash, because fbmcp-w never listens. The agent uses `remote.baseUrl: https://localhost:<port>`. Its token still comes from an environment variable.
- The code stays cross-platform, so development and tests also run on macOS. Only the service host is Windows-specific, and `UseWindowsService()` does nothing elsewhere.

### 3.2 Solution layout

```
fbmcp-c.slnx
Directory.Build.props        net10.0, nullable, warnings as errors, latest analyzers
global.json                  SDK 10.0.100, rollForward latestFeature
src/
  Fbmcp.Api/                 Host: endpoints, auth, SSE, OpenAPI, background jobs, Windows service
  Fbmcp.Api.Core/            Services: configs, agents, work and leases, runs, audit chain, retention
  Fbmcp.Api.Data/            DbContext, entities, configurations, migrations
tests/
  Fbmcp.Api.Tests/           Unit tests of the services
  Fbmcp.Api.IntegrationTests/  Every endpoint against real PostgreSQL
  Fbmcp.Api.ContractTests/   The agent API against docs/api/agent-contract.yaml
docs/
  plan.md
  api/agent-contract.yaml    Copy of fbmcp-w's openapi.yaml (the source it was copied from is noted at the top)
  api/agent.openapi.json     Generated at build time from the code
  api/operator.openapi.json  Generated at build time from the code; the portal's client is generated from it
  deploy.md                  Windows service, PostgreSQL, Keycloak, certificates
AGENTS.md
```

### 3.3 Technology

| Choice | Why |
|---|---|
| .NET 10, ASP.NET Core Minimal APIs | LTS. Minimal APIs map 1:1 onto the contract's paths, and .NET 10 has built-in SSE results (`TypedResults.ServerSentEvents`). |
| EF Core 10 + `Npgsql.EntityFrameworkCore.PostgreSQL` | Required. Code-first migrations in `Fbmcp.Api.Data`. |
| `EFCore.NamingConventions` (snake_case) | Plain PostgreSQL names (`work_items`, `lease_expires_at`). |
| `Microsoft.AspNetCore.Authentication.JwtBearer` | Checks Keycloak tokens. |
| `Microsoft.AspNetCore.OpenApi` + `Microsoft.Extensions.ApiDescription.Server` | OpenAPI 3.1 at runtime, and written to `docs/api/` at build time. |
| `jsonb` for configs, event data and run results | JSON documents the API stores and returns, and can query later. |
| `text` for raw audit lines | `jsonb` reorders keys and changes number text. The chain hash is over exact bytes (section 5.6). |
| PostgreSQL `xmin` as a concurrency token | Optimistic concurrency on work items without an extra column. |
| `FOR UPDATE SKIP LOCKED` | Each work item goes to one poller at a time. |
| `pgvector` + `Pgvector.EntityFrameworkCore` | Vector column and HNSW index for embeddings, mapped in EF Core. |
| `Microsoft.ML.OnnxRuntime` + `Microsoft.ML.Tokenizers` | Runs the embedding model on the CPU, in process. |
| `System.IO.Hashing` | XxHash64 for SimHash features. |
| xUnit | Test framework. |
| Testcontainers, or a given PostgreSQL | Testcontainers when Docker is there (macOS). Otherwise `FBMCPC_TEST_POSTGRES` points at a real server, for example on a Windows CI runner, which has PostgreSQL but cannot run Linux containers. |

---

## 4. Database schema

PostgreSQL 17 or newer (identity columns on partitioned tables), with the `vector` and `pg_trgm` extensions. Snake_case names. All times are `timestamptz` in UTC. Ids from the contract keep their length limits. Enum values are stored as text, so the database stays readable and adding a value needs no migration.

### 4.1 Tables

**`workflows`**: one row per workflow id.

| Column | Type | Null | Notes |
|---|---|---|---|
| `id` | `varchar(64)` | no | PK. Checked against `^[a-z0-9][a-z0-9_-]{0,63}$`. |
| `latest_revision` | `bigint` | no | 0 until the first revision. |
| `description` | `text` | yes | Copied from the latest config, for lists in the portal. |
| `created_at` | `timestamptz` | no | |
| `updated_at` | `timestamptz` | no | |

**`workflow_revisions`**: every stored config. Rows are never changed.

| Column | Type | Null | Notes |
|---|---|---|---|
| `workflow_id` | `varchar(64)` | no | PK part. FK → `workflows.id`. |
| `revision` | `bigint` | no | PK part. 1, 2, 3, ... The ETag is `"<workflow_id>.<revision>"`, so it is not stored. |
| `config` | `jsonb` | no | The config, without `revision` and `$schema`. |
| `hash` | `varchar(128)` | yes | The agent's canonical SHA-256, when an agent pushed it. |
| `schema_version` | `integer` | yes | The config's `schemaVersion`, when present. |
| `warnings` | `jsonb` | yes | Envelope warnings (section 5.3), shown in the portal. |
| `source` | `varchar(16)` | no | `agent` or `portal`. |
| `agent_id` | `varchar(128)` | yes | The pushing agent. FK → `agents.id`. |
| `updated_by` | `varchar(256)` | no | `agent:<id>/<actor>`, or the portal user's name. |
| `user_id` | `varchar(64)` | yes | Keycloak `sub` of the portal user. |
| `updated_at` | `timestamptz` | no | |

**`agents`**: one row per fbmcp-w instance. Created by an admin together with its first token, before the agent ever calls.

| Column | Type | Null | Notes |
|---|---|---|---|
| `id` | `varchar(128)` | no | PK. The instance's `instanceId` (letters, digits, `.`, `_`, `-`). |
| `display_name` | `varchar(256)` | yes | Set in the portal. |
| `session_id` | `varchar(128)` | yes | From the last register. |
| `host` | `varchar(256)` | yes | |
| `fbmcp_version` | `varchar(64)` | yes | |
| `native_versions` | `jsonb` | yes | `{fbme, fbmp, fbmdr, fbmdrFeatures}`. |
| `workflows` | `text[]` | no | The workflows the agent said it runs. Empty until it registers. |
| `max_concurrent_runs` | `integer` | yes | |
| `registered_at` | `timestamptz` | yes | Last register. |
| `last_seen_at` | `timestamptz` | yes | Updated by register, poll, claim and renew. |
| `disabled` | `boolean` | no | A disabled agent gets 403 on every call. |
| `created_at` | `timestamptz` | no | |
| `created_by` | `varchar(256)` | no | Portal user. |

**`agent_credentials`**: agent tokens (Q3). Only their hash is stored.

| Column | Type | Null | Notes |
|---|---|---|---|
| `id` | `uuid` | no | PK. |
| `agent_id` | `varchar(128)` | no | FK → `agents.id`. |
| `name` | `varchar(128)` | no | For people, for example "lab-mac-01, 2026 rotation". |
| `token_hash` | `bytea` | no | SHA-256 of the token. Unique. |
| `token_prefix` | `varchar(8)` | no | First characters, to recognize a token in the portal. |
| `created_at` | `timestamptz` | no | |
| `created_by` | `varchar(256)` | no | |
| `expires_at` | `timestamptz` | yes | Null: does not expire. |
| `revoked_at` | `timestamptz` | yes | |
| `last_used_at` | `timestamptz` | yes | Updated at most once a minute. |

An agent may have two live tokens at once, so a token can be rotated without downtime.

**`work_items`**: the work the portal asks for.

| Column | Type | Null | Notes |
|---|---|---|---|
| `work_id` | `varchar(128)` | no | PK. Made by fbmcp-c (a ULID), unless the caller gives one. |
| `workflow_id` | `varchar(64)` | no | FK → `workflows.id`. |
| `revision` | `bigint` | yes | Null: the latest. |
| `archives` | `text[]` | no | Paths on the agent's machine. |
| `sets` | `text[]` | no | `path=value` overrides. May hold secrets: never logged. |
| `target_agent_id` | `varchar(128)` | yes | Q4. Null: any agent that runs the workflow. FK → `agents.id`. |
| `requested_by` | `varchar(256)` | no | Portal user name; the agent records it as the actor. |
| `requested_by_user_id` | `varchar(64)` | yes | Keycloak `sub`. |
| `request_id` | `varchar(128)` | yes | Makes creation idempotent. Unique when set. |
| `status` | `varchar(16)` | no | `pending`, `claimed`, `finished`, `cancelled`, `abandoned`. |
| `offered_to` | `varchar(128)` | yes | The agent it was last offered to. |
| `offered_until` | `timestamptz` | yes | Not offered to others before this. |
| `claimed_by` | `varchar(128)` | yes | FK → `agents.id`. |
| `lease_id` | `varchar(64)` | yes | |
| `lease_expires_at` | `timestamptz` | yes | |
| `cancel_requested` | `boolean` | no | Sent to the agent on the next renew. |
| `attempts` | `integer` | no | Claims so far. |
| `max_attempts` | `integer` | no | From settings when created (default 3). |
| `run_id` | `char(26)` | yes | The run whose result finished the item. |
| `result_status` | `varchar(32)` | yes | The run's status, as the agent sent it. |
| `created_at` | `timestamptz` | no | |
| `claimed_at` | `timestamptz` | yes | |
| `finished_at` | `timestamptz` | yes | |
| `updated_at` | `timestamptz` | no | Drives the portal's live updates. |
| `xmin` | system | | Concurrency token. |

**`runs`**: one row per run id an agent reports.

| Column | Type | Null | Notes |
|---|---|---|---|
| `run_id` | `char(26)` | no | PK. ULID chosen by the agent. |
| `origin` | `varchar(8)` | no | `work` (remote work), `cycle` or `local` (`fbmcp run`). Section 5.8. |
| `work_id` | `varchar(128)` | yes | FK → `work_items.work_id`. Null for cycle and local runs. |
| `cycle_id` | `varchar(64)` | yes | From the rows or the result. |
| `agent_id` | `varchar(128)` | no | FK → `agents.id`. |
| `workflow_id` | `varchar(64)` | no | |
| `revision` | `bigint` | yes | From the rows or the result. |
| `config_hash` | `varchar(128)` | yes | From the rows or the result. Ties every row to the exact filter. |
| `row_count` | `bigint` | no | Detail rows stored so far. |
| `hash_mismatch_count` | `bigint` | no | Rows whose `row_hash` did not check out. |
| `status` | `varchar(32)` | no | `running` until `run.result`, then the agent's status as it sends it (`succeeded`, `partiallySucceeded`, `failed`, `cancelled`). Cycle and local runs send no result, so they stay `unknown`; their summaries and rows are still complete. |
| `last_seq` | `bigint` | no | Highest event seq received. |
| `created_at` | `timestamptz` | no | When fbmcp-c first heard of the run (an event or ingested rows). |
| `first_event_at` | `timestamptz` | yes | Null for cycle and local runs. |
| `last_event_at` | `timestamptz` | yes | |
| `finished_at` | `timestamptz` | yes | |
| `result` | `jsonb` | yes | The `run.result` data (the agent's `run.json`). Kept after its events are deleted. |

**`run_events`**: progress events. Deleted after the retention period (Q5).

| Column | Type | Null | Notes |
|---|---|---|---|
| `run_id` | `char(26)` | no | PK part. FK → `runs.run_id`, on delete cascade. |
| `seq` | `bigint` | no | PK part. |
| `type` | `varchar(64)` | no | `run.started`, `stage.finished`, `run.result`, ... |
| `time` | `timestamptz` | no | From the agent. |
| `data` | `jsonb` | no | |
| `received_at` | `timestamptz` | no | Used by retention. |

**`report_rows`**: the filtered detail rows (Q14). Partitioned by month on `received_at` (section 4.4).

| Column | Type | Null | Notes |
|---|---|---|---|
| `id` | `bigint` | no | PK part, identity. |
| `received_at` | `timestamptz` | no | PK part, the partition key. |
| `run_id` | `char(26)` | no | FK → `runs.run_id`. |
| `request` | `bigint` | no | The ingest request it came in. |
| `instance` | `varchar(128)` | no | Standard column. Equals the run's `agent_id`. |
| `cycle_id` | `varchar(64)` | no | Standard column; empty outside a cycle. |
| `backup_dir` | `text` | no | Standard column. |
| `workflow` | `varchar(64)` | no | Standard column. |
| `workflow_revision` | `bigint` | yes | Standard column. |
| `config_hash` | `varchar(128)` | no | Standard column. |
| `terminal` | `varchar(256)` | no | Standard column; may be empty. |
| `archive` | `text` | no | Standard column. |
| `file` | `text` | no | Standard column. |
| `line` | `bigint` | no | Standard column; 0 when line numbers are off. |
| `raw` | `text` | no | Standard column: the record as written. |
| `inner_archive` | `text` | no | Standard column (section 1.3); empty when none. |
| `event_ts` | `bigint` | yes | Standard column: epoch nanoseconds. Kept exact, because it is part of `row_hash`. |
| `ts` | `timestamptz` | yes | Generated from `event_ts` (stored), for sorting and time filters. |
| `event_date` | `varchar(10)` | yes | Standard column, as written. |
| `event_time` | `varchar(12)` | yes | Standard column, as written. |
| `attrs` | `jsonb` | no | Parsed from `event_attrs`: every attribute of the record. |
| `fields` | `jsonb` | no | The fields the workflow names itself (`level`, `msg`, ...), as fbmdr reported them. |
| `row_hash` | `bytea` | no | 32 bytes (sent as hex). Section 1.3. |
| `row_simhash` | `bigint` | no | Section 1.3. |
| `simhash_b0` … `simhash_b3` | `integer` | no | Generated (stored): the four 16-bit bands of `row_simhash`, for search (section 5.9). |
| `hash_version` | `smallint` | no | |
| `hash_ok` | `boolean` | yes | Ingest's check of `row_hash`; null for an unknown `hash_version`. |
| `embedding_text_id` | `bytea` | yes | FK → `embedding_texts.id`. |

**`run_summaries`**: one row per run and group (Q14).

| Column | Type | Null | Notes |
|---|---|---|---|
| `run_id` | `char(26)` | no | PK part. FK → `runs.run_id`, on delete cascade. |
| `group_key` | `varchar(64)` | no | PK part. SHA-256 (hex) of the canonical JSON of `group_values`. |
| `group_values` | `jsonb` | no | The group columns, for example `{"terminal": "T42", "day": "2026-11-30"}`. |
| `terminal` | `varchar(256)` | yes | Copied from `group_values` when grouped by terminal (the default), for fast filters. |
| `workflow` | `varchar(64)` | no | |
| `workflow_revision` | `bigint` | yes | |
| `config_hash` | `varchar(128)` | no | |
| `instance` | `varchar(128)` | no | |
| `cycle_id` | `varchar(64)` | no | |
| `matched` | `bigint` | no | 0 means "checked, nothing found". |
| `first_ts` | `timestamptz` | yes | |
| `last_ts` | `timestamptz` | yes | |
| `source` | `varchar(16)` | no | `result` or `reporter`: which way it arrived last. |
| `received_at` | `timestamptz` | no | |

**`embedding_models`**: the models fbmcp-c can embed with.

| Column | Type | Null | Notes |
|---|---|---|---|
| `id` | `varchar(64)` | no | PK, for example `all-minilm-l6-v2`. |
| `dimensions` | `integer` | no | 384 for the default. |
| `file_sha256` | `char(64)` | no | Of the ONNX file, so a changed file is noticed at startup. |
| `status` | `varchar(16)` | no | `indexing`, `active` (used by searches; one at a time), `retired`. |
| `created_at` | `timestamptz` | no | |
| `activated_at` | `timestamptz` | yes | |

**`embedding_texts`**: each distinct embedding text, stored once (section 5.9).

| Column | Type | Null | Notes |
|---|---|---|---|
| `id` | `bytea` | no | PK. SHA-256 of `text`. |
| `text` | `text` | no | The embedding text. |
| `row_count` | `bigint` | no | Rows pointing at it (approximate; for the portal and cleanup). |
| `created_at` | `timestamptz` | no | |

**`embeddings`**: one vector per text and model.

| Column | Type | Null | Notes |
|---|---|---|---|
| `text_id` | `bytea` | no | PK part. FK → `embedding_texts.id`, on delete cascade. |
| `model_id` | `varchar(64)` | no | PK part. FK → `embedding_models.id`. |
| `embedding` | `vector` | no | `pgvector`. Its length is the model's `dimensions`. |
| `created_at` | `timestamptz` | no | |

**`ingest_requests`**: ingest requests already stored, so a retry is not stored twice.

| Column | Type | Null | Notes |
|---|---|---|---|
| `run_id` | `char(26)` | no | PK part. FK → `runs.run_id`, on delete cascade. |
| `kind` | `varchar(16)` | no | PK part. `rows` or `summaries`. |
| `request` | `bigint` | no | PK part. fbmdr's `request_index`. |
| `row_count` | `integer` | no | |
| `received_at` | `timestamptz` | no | |

**`audit_entries`**: the off-machine copy of each agent's audit trail. Append-only.

| Column | Type | Null | Notes |
|---|---|---|---|
| `agent_id` | `varchar(128)` | no | PK part. FK → `agents.id`. |
| `seq` | `bigint` | no | PK part. |
| `raw` | `text` | no | The entry exactly as received. The chain is checked on this. |
| `hash` | `char(64)` | no | |
| `prev_hash` | `char(64)` | no | |
| `type` | `varchar(64)` | no | Copied from the entry, for search. |
| `time` | `timestamptz` | no | Copied from the entry. |
| `run_id` | `char(26)` | yes | Copied from the entry. |
| `actor` | `varchar(256)` | yes | Copied from the entry. |
| `received_at` | `timestamptz` | no | |

**`audit_chains`**: the chain state per agent.

| Column | Type | Null | Notes |
|---|---|---|---|
| `agent_id` | `varchar(128)` | no | PK. FK → `agents.id`. |
| `verified_through_seq` | `bigint` | no | Every entry up to here is present and chained. |
| `last_hash` | `char(64)` | no | Hash of that entry (64 zeros at the start). Kept even when old entries are deleted, so new ones can still be checked. |
| `broken_at_seq` | `bigint` | yes | Set once; the chain stays broken until an admin resolves it. |
| `broken_reason` | `text` | yes | |
| `broken_at` | `timestamptz` | yes | |
| `updated_at` | `timestamptz` | no | |

**`portal_actions`**: what portal users changed. Append-only.

| Column | Type | Null | Notes |
|---|---|---|---|
| `id` | `bigint` | no | PK, identity. |
| `time` | `timestamptz` | no | |
| `user_id` | `varchar(64)` | no | Keycloak `sub`. |
| `user_name` | `varchar(256)` | no | Keycloak `preferred_username`. |
| `action` | `varchar(64)` | no | `work.created`, `work.cancelled`, `config.stored`, `credential.created`, `credential.revoked`, `agent.disabled`, `audit.chain.resolved`, ... |
| `target_type` | `varchar(32)` | no | `work`, `workflow`, `agent`, `credential`. |
| `target_id` | `varchar(128)` | no | |
| `data` | `jsonb` | yes | Details. Never token values or `sets` values. |

### 4.2 Indexes and constraints

| Table | Index or constraint | For |
|---|---|---|
| `workflow_revisions` | PK (`workflow_id`, `revision`) | The last guard against two equal revisions. |
| `agent_credentials` | unique (`token_hash`) | Token lookup on every agent call. |
| `work_items` | (`status`, `workflow_id`, `created_at`) | Poll: oldest pending item. |
| `work_items` | (`target_agent_id`) where not null | Poll for targeted items. |
| `work_items` | (`lease_expires_at`) where `status = 'claimed'` | Lease expiry job. |
| `work_items` | unique (`request_id`) where not null | Idempotent creation. |
| `work_items` | (`updated_at`) | Live updates. |
| `work_items` | check `status in (...)`, check `attempts <= max_attempts` | |
| `runs` | (`work_id`), (`agent_id`, `created_at` desc), (`workflow_id`, `created_at` desc), (`origin`, `created_at` desc), (`cycle_id`) where not null | Portal lists. |
| `run_events` | (`received_at`) | Retention. |
| `report_rows` | PK (`id`, `received_at`); (`run_id`); (`workflow`, `ts`); (`terminal`, `ts`); (`archive`, `file`) | Portal search. Created on the parent table, so every partition has them. |
| `report_rows` | GIN on `attrs` and on `fields` (`jsonb_path_ops`); GIN trigram on `raw` (`pg_trgm`) | Search by attribute and field values, and by text in the line. |
| `report_rows` | (`row_hash`); (`simhash_b0`), (`simhash_b1`), (`simhash_b2`), (`simhash_b3`); (`embedding_text_id`); (`run_id`) where `hash_ok = false` | Same event, similar text, rows of a vector, failed checks. |
| `embeddings` | HNSW (`embedding::vector(<dimensions>)` `vector_cosine_ops`) where `model_id = '<id>'`, one per model | Similar meaning. Created by the code when a model is added, not by a fixed migration. |
| `embedding_texts` | (`created_at`) | The background job. |
| `run_summaries` | (`workflow`, `terminal`, `first_ts`), (`config_hash`) | Totals across runs. |
| `audit_entries` | (`agent_id`, `run_id`), (`agent_id`, `type`, `time`) | Portal search. |
| `portal_actions` | (`target_type`, `target_id`), (`time`) | Portal history. |

### 4.3 Append-only tables

`audit_entries` and `portal_actions` get a trigger (raw SQL in the migration) that refuses `UPDATE` always, and `DELETE` unless the session set `fbmcpc.retention = 'on'`. Only the retention job sets it. So a bug in the code cannot change the audit copy.

### 4.4 Partitions of `report_rows`

EF Core does not create partitioned tables, so the migration creates `report_rows` with raw SQL (`PARTITION BY RANGE (received_at)`). EF Core still maps the entity for reads.

- A daily job creates the partitions for the current and the next two months, so an insert never lacks one. A `DEFAULT` partition catches anything else, and the job logs a warning when it is not empty.
- Retention drops whole partitions (section 5.7).
- `received_at` is the partition key, not `ts`: `ts` may be missing, and old logs would otherwise land in long-gone months.
- The first migration creates the extensions `pg_trgm` (text search) and `vector` (embeddings).

### 4.5 Relations

```
workflows 1──* workflow_revisions
workflows 1──* work_items *──0..1 agents (target, claimed_by)
agents    1──* agent_credentials
agents    1──1 audit_chains
agents    1──* audit_entries
agents    1──* runs
work_items 0..1──* runs           (cycle and local runs have no work item)
runs      1──* run_events
runs      1──* report_rows
runs      1──* run_summaries
runs      1──* ingest_requests
embedding_texts 1──* report_rows
embedding_texts 1──* embeddings *──1 embedding_models
```

---

## 5. Behavior

### 5.1 Auth

Two schemes, chosen per endpoint group:

- **Agent tokens** (agent API). One handler reads `Authorization: Bearer <token>` or `X-Api-Key: <token>`, hashes it and looks it up in `agent_credentials`.
  - Unknown, expired or revoked token: 401. Disabled agent, or an `{agentId}` / `agentId` that is not the token's agent: 403.
  - Tokens are 32 random bytes, shown once in the portal when created.
- **Keycloak JWT** (operator API, SSE). `JwtBearer` with the realm as authority and `fbmcp-c` as audience.
  - The Angular portal is a public Keycloak client (`fbmcp-portal`) using the authorization code flow with PKCE.
  - Roles are client roles of `fbmcp-c`, read from `resource_access.fbmcp-c.roles`: `viewer` (read everything), `operator` (also create and cancel work, store configs), `admin` (also agents, tokens, chain resolution).
  - Settings: `Keycloak:Authority`, `Keycloak:Audience`, `Keycloak:RequireHttpsMetadata`.
- Neither scheme is accepted on the other's endpoints.
- Tokens and auth headers never appear in logs.

### 5.2 Agents (`POST /agents/{agentId}/register`)

- Update the agent's row with the registration data.
- **Active session rule:** another session is active when its `session_id` differs and `last_seen_at` is within the activity window. Then 409.
- The window is short, because a crashed agent restarting inside it exits. Default 90 s (setting `Agents:ActivityWindowSeconds`). An idle agent touches `last_seen_at` at least every ~31 s.
- Same `session_id` again (a retry): 204.

### 5.3 Configs

- `GET .../config` and `GET .../config/{revision}`: the row, with `ETag: "<workflowId>.<revision>"`.
- `PUT .../config`:
  1. In one transaction, lock the `workflows` row (`SELECT ... FOR UPDATE`), or create it for `If-None-Match: *`.
  2. Compare `If-Match` with the latest ETag. Mismatch, `If-None-Match: *` when a revision exists, or neither header: 412.
  3. Check the envelope (below). An error: 400.
  4. Insert revision `latest + 1`. Return 200 with the document and the new ETag.

**The envelope (Q7).** fbmcp-c checks the shape of a workflow config, not its content. The agent runs the full checks with the native libraries when it pulls, and rejects a bad config there. So fbmcp-c accepts newer fbmcp-w configs without an update.

| Rule | On failure |
|---|---|
| `config` is a JSON object, at most 1 MB. | Error |
| `id`, when present, is a string equal to `{workflowId}`. | Error |
| `schemaVersion`, when present, is an integer ≥ 1. | Error |
| `schemaVersion` is higher than the highest fbmcp-c knows (setting, default 1). | Warning |
| `description`, when present, is a string or null. | Error |
| Known sections (`extract`, `parse`, `report`, `bridge`, `terminal`, `summary`, `audit`), when present, are objects. Their content is not checked. | Error |
| Unknown top-level keys. | Warning; kept. |
| `revision`, `$schema`. | Removed. |

Warnings are stored with the revision and shown in the portal. Agents never get them, because the contract has no place for them. The envelope is also a named schema (`WorkflowConfigEnvelope`) in the operator OpenAPI document, with `additionalProperties: true`, so the portal knows the sections.

### 5.4 Work: poll, claim, lease

**Poll** (`GET /agents/{agentId}/work?wait=N`):
1. Pick one `pending` item the agent may run: its workflow is in the agent's `workflows`, `target_agent_id` is null or this agent, and `offered_until` is past or it was offered to this agent. Oldest first, `FOR UPDATE SKIP LOCKED`.
2. Set `offered_to` and `offered_until` (default 60 s), and return it.
3. Also offer items this agent `claimed` whose result never arrived, so the agent re-sends the result.
4. When none: check again every second until `N` seconds pass, then 204. Stop at once when the request is aborted.

**Claim** (`POST /work/{workId}/claim`):
- `pending` → `claimed` by this agent, new `lease_id`, `lease_expires_at = now + lease`, `attempts + 1`.
- Already claimed by the same agent (a retry): a fresh lease.
- Claimed by another agent with a live lease, `finished`, `cancelled`, `abandoned`, or targeted at another agent: 409. Unknown: 404.

**Renew** (`POST /work/{workId}/lease`): `lease_id` and agent match and the lease is live → extend it and return `cancel_requested`. Otherwise 409.

**Expiry job** (every 10 s): an expired `claimed` item goes back to `pending`, or to `abandoned` at `max_attempts`.

Settings: `Work:LeaseSeconds` (60), `Work:OfferSeconds` (60), `Work:MaxAttempts` (3).

### 5.5 Run events (`POST /runs/{runId}/events`)

- `workId` must exist and be claimed by `agentId` (else 403 or 404).
- Create the `runs` row on the first batch. Insert events with `ON CONFLICT (run_id, seq) DO NOTHING`.
- A `run.result` event: store its data in `runs.result`, set the run's status, and set the work item to `finished` with `result_status` and `run_id`.
- A late result from an agent that lost its lease is still stored with its run. The work item keeps the first result it gets.
- Answer 204.

### 5.6 Audit batches (`POST /audit/batches`)

- Each entry is stored as its raw JSON text.
- **Chain check**, written in fbmcp-c from fbmcp-w's documented format:
  - Canonical form: the entry without `hash` and `mac`, object keys sorted ordinally at every level, no whitespace, with relaxed JSON escaping (non-ASCII characters are not escaped).
  - `hash` = lowercase hex SHA-256 of that form.
  - `prevHash` = the previous entry's `hash`; seq 1 chains to 64 zeros.
- The `mac` stays in `raw` and is not checked (Q6).
- `acceptedThroughSeq` = `verified_through_seq` after the batch:
  - A seq already stored with the same hash: ignored.
  - A seq already stored with a different hash, or a hash or `prevHash` that does not match: the chain is marked broken at that seq.
  - A gap: entries after it are not stored; the agent re-sends them.
- The canonical form is the riskiest code here. Test vectors (section 8) cover it.

### 5.7 Retention (Q5)

A daily job deletes in small batches. Every period is a setting; 0 means "keep forever".

| Setting | Default | Deletes |
|---|---|---|
| `Retention:RunEventsDays` | 90 | `run_events` older than this (by `received_at`). Runs and their results stay. |
| `Retention:RunResultsDays` | 0 | `runs` (with their events) of finished work older than this. |
| `Retention:AuditDays` | 0 | `audit_entries` older than this. The chain state in `audit_chains` stays, so new entries still chain. |
| `Retention:ReportRowsDays` | 0 | Whole monthly partitions of `report_rows` older than this (a fast `DROP`, not row deletes). |
| `Retention:SummariesDays` | 0 | `run_summaries` older than this. |

`Retention:RunResultsDays` also deletes the rows and summaries of the runs it removes.

### 5.8 Ingest of rows and summaries (Q14)

Two endpoints that fbmdr's `http` reporter calls. They take the agent token (section 5.1), like the agent API.

| Call | Body | Answer |
|---|---|---|
| `POST /ingest/rows` | `{"request": n, "rows": [ ... ]}`, detail rows | 204 |
| `POST /ingest/summaries` | `{"request": n, "rows": [ ... ]}`, summary rows | 204 |

The workflow's reporters (fbmdr's own settings, no change in fbmcp-w):

```jsonc
"report": { "reporters": [
  { "type": "http", "url": "https://localhost:5443/ingest/rows",
    "auth": { "type": "bearer", "token": "${env:FBMCP_API_TOKEN}" },
    "body": { "mode": "batch", "format": "template", "template": "{\"request\":{{request_index}},\"rows\":{{rows}}}" },
    "batch": { "max_rows": 1000 } } ] },
"summary": { "reporters": [
  { "type": "http", "url": "https://localhost:5443/ingest/summaries",
    "auth": { "type": "bearer", "token": "${env:FBMCP_API_TOKEN}" },
    "body": { "mode": "batch", "format": "template", "template": "{\"request\":{{request_index}},\"rows\":{{rows}}}" } } ] }
```

Rules:

1. **One run per request.** Every row of a request must carry the same `run_id`, and its `instance` must be the token's agent. Otherwise 400 or 403.
2. **Unknown run.** When `runs` has no row for that `run_id`, ingest creates it: `origin` is `cycle` when `cycle_id` is set, otherwise `local`. A `run.result` that arrives later for remote work fills in `work_id` and sets `origin` to `work`.
3. **Duplicates.** fbmdr's retries send the same request again. `ingest_requests` keeps (`run_id`, `kind`, `request`); a request seen before gets 204 and changes nothing. The request is stored in the same transaction as its rows, so a request is stored whole or not at all.
4. **Detail rows.** The standard columns go into their own columns (`event_attrs` is parsed into `attrs`, `jsonb`). Every other field the workflow names goes into `fields` (`jsonb`).
5. **Hash check.** Ingest rebuilds `row_hash` from the stored columns by the rule in section 1.3. A mismatch does not lose the row: it is stored with `hash_ok = false`, counted on the run, and shown in the portal, because it means a changed row or a bug on one side. Rows with a `hash_version` fbmcp-c does not know are stored with `hash_ok` null.
6. **Embedding text.** Ingest builds each row's embedding text (section 5.9), stores it once in `embedding_texts` and points the row at it. The vector itself is made later by a background job. A text's `row_count` is added at the end of the request's transaction, so requests that share texts do not wait for each other while their rows are copied.
7. **Summary rows.** The run columns, `matched`, `first_ts` and `last_ts` are known names. Every other column is a group column and goes into `group_values` (`jsonb`). A summary row is unique per (`run_id`, `group_key`), where `group_key` is the canonical JSON of `group_values`. A row seen again (from `run.result` and from the reporter) updates the same row.
8. **Summaries from `run.result`.** When a `run.result` arrives (section 5.5), its `summary` entries are written to `run_summaries` by the same rule 7.
9. **Bulk insert.** Rows are written with PostgreSQL `COPY` (Npgsql binary import), not one `INSERT` per row. Body limit 16 MB.
10. **Warning in the portal.** The config envelope (section 5.3) warns when a workflow has no `http` reporter whose URL ends in `/ingest/rows` or `/ingest/summaries`, because its rows would not reach fbmcp-c.

Checked in fbmdr's source (`src/reporters/http/http_reporter.cpp`, `src/http_client.cpp`, `src/encode/encode.cpp`):

- The body is rendered once per request and a retry sends the same request object again, so `{{request_index}}` is the same on every attempt. It counts from 0 per reporter, and fbmcp-w makes one fbmdr context per run.
- `timestamp` fields are written in JSON as ISO 8601 strings in UTC (microseconds); ingest reads them, and `event_ts` is an `int64` field, so it stays exact.

### 5.9 Similarity search and embeddings (Q15)

Three ways to find related rows, from strictest to loosest:

| Search | Uses | Finds |
|---|---|---|
| Same event | `row_hash` (exact match, B-tree index) | The same event in other runs, workflows or archive copies. |
| Similar text | `row_simhash` (Hamming distance) | Rows with the same message shape: the same log statement with other ids, numbers or times. |
| Similar meaning | Embedding vectors (cosine distance, `pgvector`) | Rows that say something alike in other words, and rows that match a free-text question. |

All three combine with the normal filters (terminal, workflow, time range, run), so "similar to this, on terminal T42, last week" is one query.

#### SimHash search

- Distance = `bit_count((a # b)::bit(64))`. A distance up to 3 of 64 bits is "near-duplicate"; the portal lets the user pick.
- A scan of millions of rows is too slow, so the 64 bits are split into four 16-bit bands, stored as generated columns (`simhash_b0` to `simhash_b3`) with an index each. Two rows within distance 3 share at least one whole band. The query takes the rows that share a band, then checks the exact distance.

#### Embeddings

- **Model.** A small sentence model in ONNX format, run in fbmcp-c with ONNX Runtime on the CPU. Default: `all-MiniLM-L6-v2` (384 dimensions, Apache-2.0). The model file and its tokenizer files sit in a folder set by `Embeddings:ModelPath`; no network is needed. Other models (for example a multilingual one) are a setting.
- **Embedding text.** One text per row, built from its details:
  `terminal: <terminal> | file: <file name> | <key>: <value> | ... | <masked raw>`
  - Attributes are sorted by key. Values and `raw` are masked as in section 1.3 (ids, numbers and times become placeholders).
  - Date and time are left out on purpose. They are filters, and with them every row's text would be different, so nothing could be shared (below).
- **Shared texts.** Many rows give the same text: the same log statement on the same terminal. The text is stored once in `embedding_texts`, keyed by its SHA-256, and gets one vector per model in `embeddings`. So there are far fewer vectors than rows; how many fewer depends on the logs, and phase 8 measures it on real ones.
- **Background job.** Ingest only stores the text. A job takes texts without a vector for the active model (`FOR UPDATE SKIP LOCKED`, batches of 64), runs the model and stores the vectors. Ingest never waits for the model. The portal shows rows whose vector is not ready yet as "not indexed".
- **Index.** HNSW on the vector, cosine distance, one partial index per model (`WHERE model_id = ...`), because each model has its own dimension count.
- **Changing the model.** A new model is a new row in `embedding_models`. The job fills in its vectors in the background; searches use the old model until the new one is complete, then switch. Old vectors are deleted when the old model is retired.
- **Free-text search.** The portal sends a question ("disk full on the printer"); fbmcp-c embeds it with the active model and returns the nearest texts' rows, with the filters applied.
- **Settings.** `Embeddings:Enabled` (true), `Embeddings:ModelPath`, `Embeddings:BatchSize` (64), `Embeddings:Threads` (half the CPU cores, so ingest and the API keep running).
- **Cleanup.** When retention drops row partitions, texts no row points at any more are deleted, with their vectors (monthly job).

#### On Windows

- `pgvector` must be installed into PostgreSQL. On Windows it is built with Visual Studio (`nmake /F Makefile.win`) or taken from a prebuilt package; `docs/deploy.md` describes it. The first migration runs `CREATE EXTENSION vector` and fails with a clear message when it is missing.
- ONNX Runtime ships its Windows x64 native library in its NuGet package. No extra install.

---

## 6. Operator API (for the portal)

Under `/api/v1/`, Keycloak JWT only. List calls are paged (`page`, `pageSize`) and filterable, because the portal shows them as tables. Errors are RFC 7807 problem details.

| Area | Calls | Role |
|---|---|---|
| Workflows | List. Latest config. History. One revision. Diff two revisions. Store a new revision (same `If-Match` rules as agents). | read: viewer; write: operator |
| Work | Create (`workflowId`, `revision`, `archives`, `sets`, `targetAgentId`, `requestId`). List and filter. Read one. Cancel (`pending` → `cancelled`; `claimed` → `cancel_requested`). Retry an abandoned item as a new work item. | read: viewer; write: operator |
| Runs | List (also cycle and local runs). Read one with its result. Its events. | viewer |
| Rows | Search detail rows by run, workflow, terminal, archive, file, time range, text in `raw`, and values in `attrs` and `fields`. Export the result as CSV. Rows whose hash check failed. A histogram: rows counted per time bucket (event time, `from` and `to` required), optionally split by terminal, workflow, archive or file; the bucket width comes from a fixed ladder (1 s to 7 days) and edges are aligned to the Unix epoch, so the portal's charts below the day level read a few hundred numbers instead of the rows. A series: a numeric field or attribute per bucket (count, min, max, average, first, last), for charts of values over time. | viewer |
| Similar rows | Rows with the same `row_hash`. Rows near a given row by SimHash distance, or by embedding distance. Rows near a free-text question. All with the row filters and a limit. | viewer |
| Embeddings | Models and how far each is indexed. Add a model, make it active, retire one. | read: viewer; write: admin |
| Summaries | Summary rows by run, workflow, terminal or group values, and totals across runs (for example matches per terminal per day). The day of a total is the day the events happened, from the summary's `day` group column (in fbmcp-w's default `groupBy`); summaries without one, and "nothing found" rows (empty `day`), have no day. `from` and `to` are event time too: a summary matches when its events (`first_ts` to `last_ts`) overlap the range; one without event times uses the time it was received. | viewer |
| Agents | List with status (online when `last_seen_at` is inside the window), versions, workflows. Create. Disable or enable. | read: viewer; write: admin |
| Credentials | Create a token for an agent (shown once). List (prefix only). Revoke. | admin |
| Audit | Chain state per agent. Entries of an agent, by run, type or time. Mark a broken chain as resolved (recorded in `portal_actions`). | read: viewer; resolve: admin |
| Activity | `portal_actions`, by target or time. | viewer |
| Me | The current user's name and roles, for the portal's menus. | any |
| Health | `/health/live`, `/health/ready` (database reachable, migrations applied). No auth. | — |

`requested_by` on a work item comes from the Keycloak token, never from the body.

### 6.1 Live updates (Q12)

- `GET /api/v1/stream/runs/{runId}`: the run's events as SSE, starting after `Last-Event-ID` (the seq), so a reconnect loses nothing. Ends after `run.result`.
- `GET /api/v1/stream/work`: work item changes (`updated_at`), for the list views.
- The streams read the database every second. That works with one instance or several, with no extra parts.
- The browser's built-in `EventSource` cannot send an `Authorization` header. The Angular portal uses a fetch-based SSE reader instead, which can. Tokens never go into a URL.

### 6.2 Serving the portal (Q11)

Both ways are settings, so the deployment decides:

- **Same origin:** `Portal:Path` points at the built Angular files. fbmcp-c serves them with a fallback to `index.html` for client-side routes. No CORS needed.
- **Separate origin:** `Cors:Origins` lists the portal's origins. Only `/api/v1/` allows them; the agent API never does.

---

## 7. OpenAPI (Q13)

- Two documents, both generated from the code by `Microsoft.AspNetCore.OpenApi`:
  - `agent`: the nine agent calls. Served at `/openapi/agent.json`.
  - `operator`: everything under `/api/v1/`. Served at `/openapi/operator.json`.
- Both are also written to `docs/api/` at build time. A test fails when the committed files are stale.
- For a clean generated Angular client (for example with `ng-openapi-gen` or `openapi-generator`'s `typescript-angular`):
  - Every endpoint has an `operationId` and a tag per area.
  - Every body has a named schema, enums are strings, nullable fields are marked.
  - Paged lists share one shape (`items`, `page`, `pageSize`, `total`).
  - The Keycloak security scheme is declared (`oauth2`, authorization code), so tools can sign in.
- A UI for trying the API (Scalar or Swagger UI) is on in development only.

---

## 8. Testing

| Level | What |
|---|---|
| Unit | Chain check (valid, changed, missing, reordered, re-chained, reset trail, non-ASCII text, numbers). ETag and `If-Match` rules. Envelope rules. Work item states. Session rule. Retention. All with a fake `TimeProvider`. |
| Integration | Every endpoint against real PostgreSQL. Two polls never get the same item. Two claims: one wins. Two PUTs: one wins, the other gets 412. Lease expiry and re-offer. Repeated batches. Append-only triggers. Agent token vs. Keycloak token on each group (Keycloak tokens are signed by a test key in the tests). SSE resume with `Last-Event-ID`. Ingest: a repeated request stores nothing; rows of a run fbmcp-c does not know create the run; a row with another agent's `instance` is refused; partitions exist for the coming months. |
| Contract | The generated `agent` document is compared with `docs/api/agent-contract.yaml`: same paths, methods, status codes, headers and required fields. Plus a test per client fact in section 1.1 (retries, ETag form, re-claim, session rule). |
| Row hash test vectors | `row-hash-vectors.json`: records (with nested archives, duplicate attributes, null times, non-ASCII text, invalid UTF-8 replaced) and their expected `row_hash`, `row_simhash` and embedding text. The same file is kept in fbmcp-w; both sides must give the same values (Q9: data, not code). |
| Similarity | SimHash band search finds every row within distance 3 that a full scan finds. Embeddings: a fixed set of log lines where the expected nearest neighbors are known; a model switch keeps searches working while the new model indexes. |
| Audit test vectors | Audit trail files written once by fbmcp-w and saved as test data (data, not code: Q9). Every entry must verify; tampered copies must fail at the right seq. |
| End to end (phase 11) | A real `fbmcp serve` process on Windows, against fbmcp-c on the same machine: register, sync, work, events, audit. |

When fbmcp-w changes its contract, `agent-contract.yaml` is copied again by hand, and the contract tests show what fbmcp-c must change.

---

## 9. Delivery phases

| Phase | Scope | Done when |
|---|---|---|
| 0. Decisions | Section 2. Write `AGENTS.md`. | **Done.** |
| 1. Skeleton | Solution, projects, DbContext, all tables and the first migration, triggers, health checks, Windows service host, CI (macOS and Windows). | **Done on macOS.** `dotnet build` and `dotnet test` pass. The Windows service host and the Windows CI job are written, not run. |
| 2. Auth and agents | Agent tokens, Keycloak JWT, roles, agents and credentials in the operator API, `register`. | **Done.** Tests for 401, 403, 409, a restart after the window, revoked tokens and disabled agents. |
| 3. Configs | Revisions, GET/PUT with ETags, envelope, operator config calls, diff. | **Done.** ETag rules, concurrent PUTs (one wins), the envelope, and the contract tests pass. |
| 4. Work and leases | Create work, long-poll, claim, renew, cancel, expiry job, targeted work. | **Done.** Concurrent polls never share an item; expiry gives the item back to the last claimer first and ends it abandoned. |
| 5. Runs and live updates | Events, results, run views, SSE streams. | **Done.** Resent batches store each event once; the run stream resumes after Last-Event-ID and ends with the result. |
| 6. Row hashes in fbmcp-w | Done in the fbmcp-w repo: the eight new standard columns, both hashes in the bridge, its plan 10.3, the shared test vectors. | **Done** (fbmcp-w repo, not committed there). `src/Fbmcp.Pipeline/RowHashes.cs`, the eight columns in `ReportColumns.Standard`, its plan 10.3; its tests pass the shared vectors and recompute the hash of every reported row. |
| 7. Rows and summaries | Ingest endpoints, `COPY` bulk insert, request de-duplication, partitions and their job, hash check, summaries from `run.result`, row and summary search, same-event and SimHash search, CSV export. | **Done.** End to end with a real `fbmcp serve` and fbmdr's `http` reporter: 21 rows, all `hash_ok = true` (a non-ASCII line included), the summary from the reporter and from `run.result` in one row, every event, and 19 of 20 audit entries chained (the 20th, `agent.stopped`, is written after the last shipment and goes out on the next start). The fbmdr facts of 5.8 are checked in its source. |
| 8. Embeddings | Models table, embedding texts at ingest, the background job, HNSW indexes, similar-meaning and free-text search, model switch, cleanup, `pgvector` on Windows. | **Done on macOS.** With the real all-MiniLM-L6-v2: 384-dimension unit vectors, two lines of one problem at cosine 0.85 against 0.39 for an unrelated one, about 900 texts per second on an M-series CPU, and the question "printing problems" finds the printer line first. In the end-to-end run 21 rows needed 3 vectors; real logs still to measure. Windows: by the CI job. |
| 9. Audit | Raw storage, chain check, chain views, resolve. | **Done.** A real fbmcp-w trail (16 entries) verifies and is stored byte for byte; a changed entry, a gap, a resend and the append-only trigger are tested. |
| 10. OpenAPI and portal hosting | Both documents, build-time files, static portal hosting, CORS. | **Done, except the TypeScript client check.** Three documents (agent, ingest, operator), committed and checked by a test; every operator call has an operationId and a tag. |
| 11. Hardening | Retention job, body limits (16 MB on events, audit and ingest), logging review, `docs/deploy.md`. | **Done on macOS; Windows by CI.** Retention and partitions are tested, a real `fbmcp serve` ran end to end, and the host reads its settings next to the program when it runs as a Windows service. The `windows` CI job runs the tests on Windows and installs and starts the API as a service; it has not run yet. |

---

## 10. Open questions

None at the moment.
