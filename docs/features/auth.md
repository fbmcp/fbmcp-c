# Auth, agents and tokens

fbmcp-c has two kinds of callers, each with its own scheme. Neither scheme is accepted on the other's paths.

| Caller | Paths | Scheme |
|---|---|---|
| fbmcp-w agents | agent API, `/ingest/*` | Agent token |
| Portal users | `/api/v1/*` | Keycloak token, checked by fbmcp-a (roles `viewer`, `operator`, `admin`) |
| Anyone | `/health/*` | None |

## Agent tokens

- An admin creates the agent (`POST /api/v1/agents`, with the instance's `instanceId`) and then a token (`POST /api/v1/agents/{id}/credentials`). The token is `fbc_` plus 32 random bytes in base64url and is shown once.
- Only its SHA-256 is stored, with its first 8 characters as a prefix.
- An agent may have several live tokens, so a token can be rotated without downtime. A token expires after 90 days unless the admin gives `expiresAt`, and never more than a year ahead. It can be revoked.
- The handler reads `Authorization: Bearer <token>` or `X-Api-Key: <token>`. Unknown, expired or revoked: 401. A disabled agent: 403.

## Registration and the session rule

`POST /agents/{agentId}/register` records the session, host, versions, workflows and concurrency.

- Another session of the same agent id seen within `Agents:ActivityWindowSeconds` (90) gets 409, so two processes cannot run as one agent. The same `sessionId` again (a retry) succeeds.
- Poll, claim and renew update `last_seen_at`; the portal shows an agent as online while it is inside the window.
- An agent only touches the workflows it registered: it gets and claims only their work (other work: 409), reads only their configs (403 otherwise) and ingests only their rows, summaries, categories and rules (403 otherwise).
- A stolen token can register other workflows and then read their configs or write their data, but it can never change a config: agents cannot store configs.

## Portal users

- fbmcp-c never validates a token itself. It sends the bearer token to fbmcp-a and gets back the user and the roles it proves. fbmcp-a is the only service that reads Keycloak beyond the sign-in page.
- The answer is cached for `Auth:CacheTtl` (60 seconds). If fbmcp-a cannot be reached, a token it checked earlier keeps working; one it never saw is refused.
- Roles are `viewer` (reads everything), `operator` (also creates and cancels work, stores configs) and `admin` (also manages agents, tokens, audit chains, users and roles).
- Each user may send at most `RateLimit:ApiPerMinute` requests a minute to `/api/v1` (default 600), counted per user. More get 429 with `Retry-After: 60`. The agent and ingest APIs have no limit.

## Security events

Every refused request writes one warning to the log category `Fbmcp.Security`: `unauthenticated` (401), `forbidden` (403) or `rate-limited` (429), with the method, the path without its query, the user or agent, and the client address.

Behind a reverse proxy, `ForwardedHeaders:KnownProxies` lists the proxies' addresses. From those only, fbmcp-c reads the last hop of `X-Forwarded-For` and `X-Forwarded-Proto`, so the log and the rate limit see the real client. Empty: the headers are never read.

## Secrets

`sets` entries on work items (`path=value`) may hold secrets. They go to the agent. The operator API and `portal_actions` show only their names.
