# Authentication, RBAC, and Request Security

`fbmcp-c` separates human/service operator authentication (delegated to `fbmcp-a` / Keycloak) from `fbmcp-w` agent authentication (managed locally in PostgreSQL).

## Portal and Operator Authentication (`fbmcp-a`)

Configured via `AddFbmcpAuth` from `Fbmcp.Auth.Client` (`src/Fbmcp.Api/Program.cs`):

- **Settings**: `Auth:ServiceUrl` (default `http://localhost:5120`), `Auth:ServiceSecret`, `Auth:Audience` (`fbmcp-c`).
- **Mechanism**: Validates Keycloak OIDC bearer JWTs through `fbmcp-a` and extracts user subject, display name, and role claims (`PortalUserClaims`).
- **Policies**:
  - `Viewer` (`AuthPolicies.Viewer`): read-only access to workflows, runs, rows, analytics, dashboards, reports, alerts, traces, topology, ML queries, licenses, and OpenAPI documents.
  - `Operator` (`AuthPolicies.Operator`): Viewer permissions plus mutating workflow configs/thresholds/cursors, creating/cancelling/retrying work, acknowledging/resolving alerts, creating silences and change events, managing schedules/prompts/detection/hygiene settings, running the sandbox, uploading workflow files, training/deleting ML models, ingesting traces, editing topology edges, and reviewing home pairs.
  - `Admin` (`AuthPolicies.Admin`): Operator permissions plus creating/enabling/disabling agents, managing agent credentials, resolving broken audit chains, uploading licenses, managing notification channels and routes, configuring per-workflow retention policies, reading assistant feedback, and viewing portal usage reports.

## Agent Token Authentication

Implemented in `src/Fbmcp.Api/Auth/AgentTokenHandler.cs` and `src/Fbmcp.Api.Core/Agents/CredentialService.cs`:

- Scheme `AgentToken` accepts `Authorization: Bearer <token>` or `X-Api-Key: <token>`.
- Tokens are stored hashed (`agent_credentials.token_hash`, unique index) with an 8-character `token_prefix` for display. Plaintext tokens are returned only once at creation.
- Unknown, revoked, or expired tokens return `401 Unauthorized`.
- A disabled agent authenticates with `agent_disabled=true`, which causes the `agent` authorization policy to return `403 Forbidden`.
- Admin endpoints for agent and credential management (`AdminEndpoints.cs`):
  - `GET /api/v1/agents`, `GET /api/v1/agents/{agentId}` (`Viewer`)
  - `POST /api/v1/agents`, `POST /api/v1/agents/{agentId}/disable`, `POST /api/v1/agents/{agentId}/enable` (`Admin`)
  - `GET /api/v1/agents/{agentId}/credentials`, `POST /api/v1/agents/{agentId}/credentials`, `POST /api/v1/credentials/{credentialId}/revoke` (`Admin`)

## Rate Limiting

Implemented in `src/Fbmcp.Api/Hosting/ApiRateLimit.cs`:

- Fixed-window rate limiter policy `portal-user` applies to all `/api/v1/*` routes after authorization.
- Keyed by authenticated user subject (`AuthClaims.Subject`), falling back to client IP.
- Limit is `RateLimit:ApiPerMinute` (default `600` requests/minute, `QueueLimit = 0`).
- Exceeding the limit returns `429 Too Many Requests` with `Retry-After: 60`.
- Agent (`/agents/*`, `/work/*`, `/runs/*`, `/audit/*`, `/workflows/*`) and ingest (`/ingest/*`) routes are never rate-limited.

## Reverse Proxy Headers

Implemented in `src/Fbmcp.Api/Hosting/ProxyHeaders.cs`:

- `ForwardedHeaders:KnownProxies` lists trusted proxy IP addresses (IPv4 addresses are also registered as IPv4-mapped IPv6).
- When empty (the default), `X-Forwarded-For` and `X-Forwarded-Proto` are ignored.
- When populated, `ForwardLimit = 1` reads only the last hop from listed proxies so security logs and rate limiting observe the real client IP.

## Security Event Logging

Implemented in `src/Fbmcp.Api/Hosting/SecurityEvents.cs`:

- Logs a warning to category `Fbmcp.Security` for every `401` (`unauthenticated`), `403` (`forbidden`), and `429` (`rate-limited`) response.
- Records HTTP method, path (without query string), user subject, agent ID, and client IP.

## CORS

- Policy `portal` applies only to `/api/v1/*` using `Cors:Origins`.
- Allows any header and method, and exposes `ETag`, `Location`, and `Content-Disposition`.
- Agent and ingest endpoints never enable CORS.

With `Access:SeparateUsers=true` the calls about other users and about the installation need the `operator` role ([separate-users.md](./separate-users.md)).
