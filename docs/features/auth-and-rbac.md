# Authentication, RBAC, and Request Security

`fbmcp-c` separates human/service operator authentication (delegated to `fbmcp-a` / Keycloak) from `fbmcp-w` agent authentication (managed locally in PostgreSQL).

## Portal and Operator Authentication (`fbmcp-a`)

Configured via `AddFbmcpAuth` from `Fbmcp.Auth.Client` (`src/Fbmcp.Api/Program.cs`):

- **Settings**: `Auth:ServiceUrl` (default `https://localhost:5120`), `Auth:Audience` (`fbmcp-c`).
- **Mechanism**: Asks `fbmcp-a` at every request whether the token still counts, and extracts user subject, display name, and role claims (`PortalUserClaims`).
- **Permissions**: every `/api/v1` call asks for one named permission. `Fbmcp.Auth.Permissions` in `fbmcp-a` says which role has which permission; `src/Fbmcp.Api/Hosting/RoutePermissions.cs` says which call asks for which permission, by operation id.

| Permission | Who has it | Calls |
| :--- | :--- | :--- |
| `records.use` | member, viewer, operator, admin | Only the signed license token, which the portal checks before it opens. |
| `data.read` | viewer, operator, admin | Workflows, rows, totals, reports' numbers, detection settings (read), licenses (read), OpenAPI documents. |
| `own.manage` | viewer, operator, admin | The caller's own dashboards, reports, filters and workflow groups. |
| `account.manage` | member, viewer, operator, admin | A copy of everything about the caller ([own-data-and-deletion.md](./own-data-and-deletion.md)). |
| `operations.read` | viewer (not with separate users), operator, admin | Run logs, alerts, silences, traces, topology, monitoring status, ML queries, config revisions. |
| `operations.manage` | operator, admin | Work, uploads, alerts, silences, change events, trace ingest, topology edges, home pairs, making and delivering a report, deleting an automatic report. |
| `support.use` | operator, admin | None here: `fbmcp-crud` asks for it. |
| `workflows.manage` | admin | Workflow configs, thresholds, source cursors, rule preview, sandbox. |
| `agents.manage` | admin | Agents, their workflows and their credentials. |
| `detection.manage` | admin | Detection settings, training and deleting ML models. |
| `hygiene.manage` | admin | Retention per workflow, reading included. |
| `reports.schedule` | admin | Report schedules. |
| `alerting.manage` | admin | Notification channels and routes, reading included. |
| `ai.manage` | admin | Assistant prompts, and reading the feedback on answers. |
| `licenses.manage` | admin | Uploading licenses, entitlements. |
| `audit.read` | admin | Audit chains and the activity log. |
| `usage.read` | admin | Portal usage. |
| `personal.read` | admin | Fields marked as personal come back without the mask. |

- **Refused by default**: `RequirePermissions` runs over the whole `/api/v1` group at startup. A call that is not in `RoutePermissions` is refused to everyone, and a call that allows anonymous callers stops the start.
- A token without a known role has no permission and gets `403` on every call.
- `PermissionTests` makes every call with no token, no role, `member`, `viewer`, `operator` and `admin`, with and without separate users, against a list written out in the test.

## Agent Token Authentication

Implemented in `src/Fbmcp.Api/Auth/AgentTokenHandler.cs` and `src/Fbmcp.Api.Core/Agents/CredentialService.cs`:

- Scheme `AgentToken` accepts `Authorization: Bearer <token>` or `X-Api-Key: <token>`.
- Agent tokens start with `fbc_`. `PortalTokenHandler`, the default scheme, does not send them to `fbmcp-a`; outside the `agent` policy such a caller is anonymous and gets `401 Unauthorized`.
- Tokens are stored hashed (`agent_credentials.token_hash`, unique index) with an 8-character `token_prefix` for display. Plaintext tokens are returned only once at creation.
- Unknown, revoked, or expired tokens return `401 Unauthorized`.
- A disabled agent authenticates with `agent_disabled=true`, which causes the `agent` authorization policy to return `403 Forbidden`.
- Admin endpoints for agent and credential management (`AdminEndpoints.cs`):
  - `GET /api/v1/agents`, `GET /api/v1/agents/{agentId}` (`data.read`)
  - `POST /api/v1/agents`, `POST /api/v1/agents/{agentId}/disable`, `POST /api/v1/agents/{agentId}/enable` (`agents.manage`)
  - `GET /api/v1/agents/{agentId}/credentials`, `POST /api/v1/agents/{agentId}/credentials`, `POST /api/v1/credentials/{credentialId}/revoke` (`agents.manage`)

## Rate Limiting

Implemented in `src/Fbmcp.Api/Hosting/ApiRateLimit.cs`:

- Fixed-window rate limiter policy `portal-user` applies to all `/api/v1/*` routes after authorization.
- Keyed by authenticated user subject (`AuthClaims.Subject`), falling back to client IP.
- Limit is `RateLimit:ApiPerMinute` (default `600` requests/minute, `QueueLimit = 0`).
- Exceeding the limit returns `429 Too Many Requests` with `Retry-After: 60`.
- Agent (`/agents/*`, `/work/*`, `/runs/*`, `/audit/*`, `/workflows/*`) and ingest (`/ingest/*`) routes are never rate-limited.

## Callers

`fbmcp-c` answers on `Service:Port` (`5081`) only with TLS and to services of the same installation, which it knows by their certificates (`Fbmcp.Auth.Identity`). `Service:LocalPort` (`5080`) is for its own container: the healthcheck and the agent beside it. The workflows name this port as the address to which their rows go (`http://127.0.0.1:5080/ingest/rows`).

| Path | Who may call it |
| :--- | :--- |
| `/api/v1/*` | `fbmcp-gateway`, `fbmcp-query`, `fbmcp-admin`, `fbmcp-assist`, and the proxy for programs with tokens of their own |
| `/openapi/*` | `fbmcp-gateway`, the proxy |
| `/api/v1/own-data` | `fbmcp-gateway` |
| `/internal/v1/assistant-usage` | `fbmcp-assist`, `fbmcp-crud-real-estate`, `fbmcp-messages` |
| Agent and ingest paths | The agent in the same container, and the proxy for agents elsewhere |
| `/health/*` | The same container, the proxy |

Any other caller gets `403`, whatever token it has. The address of a user is taken only from the proxy and the gateway.

## Security Event Logging

Implemented in `src/Fbmcp.Api/Hosting/SecurityEvents.cs`:

- Logs a warning to category `Fbmcp.Security` for every `401` (`unauthenticated`), `403` (`forbidden`), and `429` (`rate-limited`) response.
- Records HTTP method, path (without query string), user subject, agent ID, and client IP.
- `Fbmcp.Auth` logs which permission was missing, and which service was refused by its certificate. The second kind never reaches this logger.
- Each line names the request's ID, which the browser gets as `X-Request-Id`.

With `Access:SeparateUsers=true` a viewer has no `operations.read`: the calls about how the installation runs are for operators and admins ([separate-users.md](./separate-users.md)).
