# Auth, agents and tokens

fbmcp-c has two kinds of callers, each with its own scheme. Neither scheme is accepted on the other's paths (`src/Fbmcp.Api/Program.cs:88`).

| Caller | Paths | Scheme |
|---|---|---|
| fbmcp-w agents | agent API, `/ingest/*` | Agent token (policy `agent`) |
| Portal users | `/api/v1/*` | Keycloak JWT (policies `viewer`, `operator`, `admin`) |
| Anyone | `/health/*`, `/openapi/*` | None |

## Agent tokens

- An admin creates the agent (`POST /api/v1/agents`, with the instance's `instanceId`) and then a token (`POST /api/v1/agents/{id}/credentials`). The token is `fbc_` plus 32 random bytes in base64url. It is shown once.
- Only its SHA-256 is stored, with its first 8 characters as a prefix to recognize it (`src/Fbmcp.Api.Core/Agents/CredentialService.cs:36`).
- An agent may have several live tokens, so a token can be rotated without downtime. A token can expire, and can be revoked (`POST /api/v1/credentials/{id}/revoke`).
- The handler reads `Authorization: Bearer <token>` or `X-Api-Key: <token>` (`src/Fbmcp.Api/Auth/AgentTokenHandler.cs:23`). Unknown, expired or revoked: 401. A disabled agent: 403.

## Registration and the session rule

`POST /agents/{agentId}/register` records the agent's session, host, versions, workflows and concurrency (`src/Fbmcp.Api.Core/Agents/AgentRegistry.cs:29`).

- When another session of the same agent id was seen within `Agents:ActivityWindowSeconds` (90), the answer is 409 and fbmcp-w stops. This keeps two processes from running as one agent.
- The same `sessionId` again (a retry) succeeds.
- Poll, claim and renew update `last_seen_at`. The portal shows an agent as online while `last_seen_at` is inside the window.
- An agent only gets work for the workflows it registered.

## Portal users (Keycloak)

- JWT bearer with `Keycloak:Authority` as the realm and `Keycloak:Audience` (`fbmcp-c`) as the audience.
- Roles are client roles of `Keycloak:ClientId`, read from `resource_access.<client>.roles` (`src/Fbmcp.Api/Auth/KeycloakSetup.cs:57`):
  - `viewer` reads everything;
  - `operator` also creates and cancels work and stores configs;
  - `admin` also manages agents, tokens and audit chains.
- `GET /api/v1/me` returns the user's name and roles for the portal's menus.
- Every change a user makes is recorded in `portal_actions` (append-only), never with token or `sets` values.

## Secrets

`sets` entries on work items (`path=value`) may hold secrets. They go to the agent. The operator API shows only their names (`setNames`), and `portal_actions` records only the names too (`src/Fbmcp.Api/Operator/WorkflowAndWorkEndpoints.cs:127`).
