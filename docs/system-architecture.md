# `fbmcp-c` in the `fbmcp-suite` System Architecture

`fbmcp-c` is the central control plane, data store, and analytics API of `fbmcp-suite`. It sits between ingestion agents (`fbmcp-w`), PostgreSQL 17, identity (`fbmcp-a`), internal analytics/AI services (`fbmcp-ml`, `fbmcp-assist`, `fbmcp-crud-monitoring`), and operator clients (`daph`, `fbmcp-query`, `fbmcp-admin`).

## Suite Topology

```
                        +--------------------+
                        |   Caddy Proxy      |  (edge network, ports 80/443)
                        +---------+----------+
                                  |
        +-------------------------+-------------------------+
        |                         |                         |
        v                         v                         v
+-------+-------+         +-------+-------+         +-------+-------+
|     daph      |         |  fbmcp-query  |         |  fbmcp-admin  |
|  Angular SPA  |         | Read-only MCP |         |   Admin MCP   |
+-------+-------+         +-------+-------+         +-------+-------+
        |                         |                         |
        +------------+------------+------------+------------+
                     | (JWT validated via fbmcp-a)
                     v
            +--------+--------+       +-------------------+
            |     fbmcp-c     |<----->|     fbmcp-a       | (auth network, :5120)
            |  Control Plane  |       |  Keycloak 26.4    |
            |   API (:5080)   |       +-------------------+
            +--+--+--+--+--+--+
               |  |  |  |  |
   +-----------+  |  |  |  +------------------------+
   | (loopback    |  |  |                           |
   |  HTTP)       |  |  | (app network)             | (data network, internal)
   v              |  |  +-------------------+       v
+--+---------+    |  |                      |   +---+-----------+
|  fbmcp-w   |    |  |                      |   | PostgreSQL 17 |
|   Agent    |    |  v                      v   |  db: fbmcpc   |
| (also      |    | +------------+  +-------+---+---------------+
|  embedded  |    | |  fbmcp-ml  |  | fbmcp-assist (:5100)      |
|  sandbox)  |    | |   (:5250)  |  | fbmcp-crud-monitoring     |
+------------+    | +------------+  | (:5130)                   |
                  +-----------------+---------------------------+
```

## Inbound Integrations

### Ingestion Agents (`fbmcp-w`)
- `fbmcp-w` agents connect to `fbmcp-c` using agent tokens (`Authorization: Bearer` or `X-Api-Key`) issued via `POST /api/v1/agents/{agentId}/credentials`.
- In `fbmcp-docker`, the `fbmcp-w` container shares `fbmcp-c`'s network namespace (`network_mode: "service:fbmcp-c"`) and posts to `http://127.0.0.1:5080` over loopback.
- Agents call the agent contract (`/agents/{agentId}/register`, `/workflows/{workflowId}/config`, `/agents/{agentId}/work`, `/work/{workId}/claim`, `/work/{workId}/lease`, `/runs/{runId}/events`, `/audit/batches`, `/workflows/{workflowId}/source/*`) and push data to `/ingest/*` (`/ingest/segments`, `/ingest/rows`, `/ingest/summaries`, `/ingest/categories`, `/ingest/measures`, `/ingest/rules`, `/ingest/runs`).

### Operator Clients (`daph`, `fbmcp-query`, `fbmcp-admin`, `fbmcp-assist`)
- All operator clients call `/api/v1/*` with Keycloak JWTs issued for audience `fbmcp-c`.
- `daph` (Angular SPA) uses OpenAPI clients generated from `docs/api/operator.openapi.json` and authenticates users through Keycloak (`realms/fbmcp`, client `fbmcp-portal`). When `Portal:Path` is set, `fbmcp-c` can also serve `daph`'s static assets directly on the same origin.
- `fbmcp-query` (read-only MCP server, port `5090`) and `fbmcp-admin` (admin MCP server, port `5110`) exchange user tokens via `fbmcp-a` (RFC 8693) and call `/api/v1/*` on the user's behalf.
- `fbmcp-assist` (port `5100`) validates dashboard tile proposals against `POST /api/v1/tiles/check` and reads assistant prompts/feedback from `/api/v1/assistant/*`.

## Outbound Integrations

### Authentication (`fbmcp-a`)
- `Fbmcp.Api` references `Fbmcp.Auth.Client` (from `$(FbmcpARoot)`).
- Configured via `Auth:ServiceUrl` (default `http://localhost:5120`), `Auth:ServiceSecret`, and `Auth:Audience` (`fbmcp-c`).
- Every `/api/v1/*` request validates its bearer token and role claims (`Viewer`, `Operator`, `Admin`) through `fbmcp-a`.

### Database (`PostgreSQL 17`)
- Connected over the isolated `data` network (`ConnectionStrings:Database`, database `fbmcpc`, role `fbmcpc_app` in Docker).
- Stores all control-plane metadata, compressed row segments, rollups, dedupe history, alerts, traces, topology, and append-only audit logs.

### Classical ML Engine (`fbmcp-ml`)
- Optional internal HTTP service (`Ml:BaseUrl`, e.g. `http://fbmcp-ml:5250`, authenticated with `Ml:Secret` as a Bearer token).
- `fbmcp-ml` runs exclusively on the internal `app` network. `daph` and MCP clients never call `fbmcp-ml` directly; `fbmcp-c` proxies requests through `/api/v1/ml/*` so auth and RBAC remain enforced.
- `HomesJob` also calls `fbmcp-ml` when matching cross-agency property listings.

### AI Assistant (`fbmcp-assist`)
- Optional internal HTTP integration (`Assist:BaseUrl`, e.g. `http://fbmcp-assist:5100`, authenticated with header `X-Fbmcp-Internal-Secret` using `Assist:Secret`).
- `AutoReportJob` posts report facts to `POST /internal/v1/report-summary` to attach AI-written executive summaries to automatic report documents. No raw log rows or user tokens are sent.

### Incident Management (`fbmcp-crud-monitoring`)
- Optional internal HTTP integration (`Alerts:IncidentsBaseUrl`, e.g. `http://fbmcp-crud-monitoring:5130`, authenticated with `Alerts:IncidentsSecret` as a Bearer token).
- `AlertEvaluatorJob` calls `POST /api/v1/incidents` to create or reuse incidents when alerts fire, and `PATCH /api/v1/incidents/{id}` + `POST /api/v1/incidents/{id}/comments` to auto-resolve them when alerts recover.

### Embedded `fbmcp-w` Process (Sandbox and Portal Upload)
- Inside the `fbmcp-c` container (or host installation), a bundled `fbmcp-w` binary (`Sandbox:FbmcpWPath` / `PortalIngest:FbmcpWPath`, e.g. `/app/fbmcp-w/fbmcp`) is spawned as an isolated child process for:
  - **Workflow Sandbox** (`SandboxService`, `POST /api/v1/sandbox/run`): runs `fbmcp sandbox` in a temporary directory with strict CPU/time/memory/disk bounds and stores nothing.
  - **Portal File Upload Ingestion** (`PortalIngestService`, `POST /api/v1/workflows/{workflowId}/ingest`): runs `fbmcp run` with a short-lived `FBMCP_PORTAL_TOKEN` that ingests uploaded files/archives back into `fbmcp-c`'s own `/ingest/*` endpoints.

### Outbound Notification Channels
- `NotificationDispatcher` sends alert notifications and headless report deliveries to configured Slack, Microsoft Teams, PagerDuty, Opsgenie, SMTP Email, or HMAC-signed Webhook endpoints.

## Headless Monitoring Mode

When `Monitoring:Headless=true` and `Portal:Path` is empty (configured in `fbmcp-docker/docker-compose.headless.yml`):

- `/api/v1/*` operator endpoints and `AutoReportJob` require only the `fbmcp-c` license and do not require a `daph` license.
- `Alerts:AlertLinkTemplate` (with placeholders `{workspace}`, `{alertId}`, `{workflowId}`, `{entity}`) or `Alerts:PortalBaseUrl` controls notification deep-links; when both are empty, notifications omit portal links.
- External dashboards, OEM UIs, Prometheus scrapers (`GET /api/v1/monitoring/metrics`), and MCP servers consume the full operator API without deploying `daph`.
