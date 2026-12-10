# Auth, agents and tokens

fbmcp-c has two kinds of callers, each with its own scheme. Neither scheme is accepted on the other's paths (`src/Fbmcp.Api/Program.cs:88`).

| Caller | Paths | Scheme |
|---|---|---|
| fbmcp-w agents | agent API, `/ingest/*` | Agent token (policy `agent`) |
| Portal users | `/api/v1/*` | Keycloak token, checked by fbmcp-a (policies `viewer`, `operator`, `admin`) |
| Anyone | `/health/*` | None |
| Any portal user (viewer or more) | `/openapi/*` | Keycloak token, checked by fbmcp-a |

## Agent tokens

- An admin creates the agent (`POST /api/v1/agents`, with the instance's `instanceId`) and then a token (`POST /api/v1/agents/{id}/credentials`). The token is `fbc_` plus 32 random bytes in base64url. It is shown once.
- Only its SHA-256 is stored, with its first 8 characters as a prefix to recognize it (`src/Fbmcp.Api.Core/Agents/CredentialService.cs:36`).
- An agent may have several live tokens, so a token can be rotated without downtime. Every token expires: after 90 days unless the admin gives `expiresAt`, and never more than a year ahead (`src/Fbmcp.Api/Operator/AdminEndpoints.cs`). A token can also be revoked (`POST /api/v1/credentials/{id}/revoke`).
- The handler reads `Authorization: Bearer <token>` or `X-Api-Key: <token>` (`src/Fbmcp.Api/Auth/AgentTokenHandler.cs:23`). Unknown, expired or revoked: 401. A disabled agent: 403.

## Registration and the session rule

`POST /agents/{agentId}/register` records the agent's session, host, versions, workflows and concurrency (`src/Fbmcp.Api.Core/Agents/AgentRegistry.cs:29`).

- When another session of the same agent id was seen within `Agents:ActivityWindowSeconds` (90), the answer is 409 and fbmcp-w stops. This keeps two processes from running as one agent.
- The same `sessionId` again (a retry) succeeds.
- Poll, claim and renew update `last_seen_at`. The portal shows an agent as online while `last_seen_at` is inside the window.
- An agent only touches the workflows it registered (`src/Fbmcp.Api.Core/Agents/AgentWorkflows.cs`):
  - it gets and claims work only for them (a claim of other work answers 409);
  - it reads only their configs (403 otherwise);
  - it ingests rows, summaries, categories and rules only for them (403 otherwise).
- The list is what the agent registers. A stolen token can register other workflows and then read their configs or
  write their data, but it can never change a config: agents cannot store configs.

## Portal users (Keycloak, through fbmcp-a)

- fbmcp-c never validates a token itself. The `Auth` scheme sends the bearer token to fbmcp-a
  (`/internal/v1/introspect`, audience `fbmcp-c`) and gets back the user and the roles it proves
  (`src/Fbmcp.Api/Auth/PortalUserClaims.cs`). fbmcp-a is the only service that reads Keycloak beyond the sign-in page.
- The answer is cached in fbmcp-c for `Auth:CacheTtl` (60 seconds), so fbmcp-a is asked about a token once a minute at
  most. If fbmcp-a cannot be reached, a token it checked earlier keeps working; one it never saw is refused.
- Roles are client roles of fbmcp-a's `fbmcp-a` client: `viewer` reads everything; `operator` also creates and
  cancels work and stores configs; `admin` also manages agents, tokens, audit chains, users and roles. While an
  installation moves from the old layout, the roles of the old `fbmcp-c` client are read too
  (`Keycloak:LegacyRolesClient` in fbmcp-a). Which role each endpoint needs is decided here.
- The portal's own reads live in fbmcp-a now: `GET /v1/me` returns the user's name and roles, `GET /v1/users`
  searches the realm's users for the share dialog. `/api/v1/me` and `/api/v1/users` are gone.
- Every change a user makes is recorded in `portal_actions` (append-only), never with token or `sets` values.
- Each user may send at most `RateLimit:ApiPerMinute` requests a minute to `/api/v1` (default 600), counted per `sub`.
  More get 429 with `Retry-After: 60` (`src/Fbmcp.Api/Hosting/ApiRateLimit.cs`). The agent and ingest APIs have no
  limit, so an agent's batches are never dropped.

## Security events

Every refused request writes one warning to the log category `Fbmcp.Security`
(`src/Fbmcp.Api/Hosting/SecurityEvents.cs`): `unauthenticated` (401), `forbidden` (403) or `rate-limited` (429), with
the method, the path without its query, the user (`sub`) or agent, and the client address. Point a log collector's
alerts at this category to see token guessing, role probing or a flooding client.

Behind a reverse proxy every request comes from the proxy. `ForwardedHeaders:KnownProxies` lists the proxies' IP
addresses (`src/Fbmcp.Api/Hosting/ProxyHeaders.cs`). From those, and only those, fbmcp-c reads the last hop of
`X-Forwarded-For` (and `X-Forwarded-Proto`), so the log and the rate limit see the real client address. A header sent
by anyone else is ignored, so it cannot hide or fake an address. Empty (the default): the headers are never read.
fbmcp-docker sets the proxy's fixed address here.

## Secrets

`sets` entries on work items (`path=value`) may hold secrets. They go to the agent. The operator API shows only their names (`setNames`), and `portal_actions` records only the names too (`src/Fbmcp.Api/Operator/WorkflowAndWorkEndpoints.cs:127`).
