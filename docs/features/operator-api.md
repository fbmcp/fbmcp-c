# Operator API and portal hosting

The operator API is the backend of the portal (daph). It lives under `/api/v1/`, takes Keycloak access tokens, checked by fbmcp-a ([auth.md](auth.md)), and speaks JSON. Errors are RFC 7807 problem details.

## Calls

| Area | Calls | Role (read / write) | Details |
|---|---|---|---|
| Workflows | list, latest, revisions, one revision, diff, store | viewer / operator | [configs.md](configs.md) |
| Work | create, list, read, cancel, retry | viewer / operator | [work-and-leases.md](work-and-leases.md) |
| Runs | list, read with result, events | viewer | [runs.md](runs.md) |
| Rows | search, one row, histogram, series, numeric attributes | viewer | [row-queries.md](row-queries.md) |
| Summaries | list, totals | viewer | [summaries.md](summaries.md) |
| Categories | top values, totals | viewer | [categories.md](categories.md) |
| Measures | `GET /measures`: a dataset measure per value of one dimension, paged, sorted and searchable; `GET /measures/distribution`: the spread of one value; `POST /measures/join`: workflows side by side by subject | viewer | [measures.md](measures.md) |
| Overview | `GET /overview?at=`: every workflow's baseline days, last 24 hours, terminals and rule numbers in one answer (`OverviewQueries.cs`) | viewer | [summaries.md](summaries.md) |
| Reports | `GET /reports?workflow=&from=&to=`: a top-down report of whole UTC days against a comparison range: summary, periods, the worst period, issues, worst and best terminals, chart data with facts (`ReportService.cs`) | viewer | [reports.md](reports.md) |
| Workflow thresholds | `PUT /workflows/{id}/thresholds`: the attention thresholds this workflow overrides (`eventsRatio`, `eventsMinExtra`, `terminalRatio`, `terminalMinExtra`, `failRatio`, `failMin`, `slowRatio`, `slowMin`); `{}` clears them. Returned as `thresholds` by `/overview` and `/workflows` | operator | the portal's overview.md |
| Rules | list, totals, histogram, durations | viewer | [rules.md](rules.md) |
| Agents | list (with online state), read, create, disable, enable | viewer / admin | [auth.md](auth.md) |
| Credentials | list (prefix only), create (token shown once), revoke | admin | [auth.md](auth.md) |
| Audit | chain state, entries, resolve a broken chain | viewer / admin | [audit.md](audit.md) |
| Activity | `portal_actions`, by target or time | viewer | |
| Usage | the portal reports active time and actions (any user); admins read who spent time where | viewer (report) / admin (read) | [usage.md](usage.md) |
| Me | the user's name and roles | viewer | |
| Sandbox | `GET /sandbox/status`, `POST /sandbox/run` (multipart): run a workflow config on one upload or paste; nothing stored | operator | [sandbox.md](sandbox.md) |
| Dashboards | the user's own AI-mode dashboards, tile spec check | viewer | [dashboards.md](dashboards.md) |
| Saved filters | `GET` and `PUT /saved-filters`: the user's named filters (time, workflows, source, conditions) for the portal's top filter bar, replaced whole with `If-Match` | viewer | [saved-filters.md](saved-filters.md) |
| Workflow groups | `GET` and `PUT /workflow-groups`: the user's named sets of workflows for the portal's workflow picker, replaced whole with `If-Match` | viewer | [workflow-groups.md](workflow-groups.md) |
| Streams | run events, work changes (SSE) | viewer | [live-updates.md](live-updates.md) |

Lists are paged with `page` and `pageSize` (1 to 500, default 50) and share one shape:

```json
{"items":[ ... ],"page":1,"pageSize":50,"total":1234}
```

Health checks need no token: `/health/live` (the process answers) and `/health/ready` (the database answers and every migration is applied).

## OpenAPI

Three documents are generated from the code and served at `/openapi/{name}.json` (`src/Fbmcp.Api/Hosting/OpenApiSetup.cs:21`):

| Document | For | Committed copy |
|---|---|---|
| `agent` | fbmcp-w | `docs/api/agent.openapi.json` |
| `ingest` | fbmcp-w and fbmdr's `http` reporter | `docs/api/ingest.openapi.json` |
| `operator` | daph (its client is generated from it) | `docs/api/operator.openapi.json` |

Every operator call has an `operationId` and a tag. A test fails when a committed copy is stale; `FBMCPC_UPDATE_OPENAPI=1 dotnet test` rewrites them (`tests/Fbmcp.Api.IntegrationTests/OpenApiTests.cs:24`).

## Serving the portal

Two ways, chosen by settings (`src/Fbmcp.Api/Program.cs:95`):

- **Same origin.** `Portal:Path` points at the built Angular files. fbmcp-c serves them, and any path that is not an API path falls back to `index.html`. No CORS is needed.
- **Separate origin.** `Cors:Origins` lists the portal's origins. Only `/api/v1/` allows them; the agent and ingest APIs never do. `ETag` and `Location` are exposed to the browser.
