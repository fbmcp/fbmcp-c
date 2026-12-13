# Operator API and portal hosting

The operator API is the backend of the portal (daph). It lives under `/api/v1/`, takes Keycloak access tokens, checked by fbmcp-a ([auth.md](auth.md)), and speaks JSON. Errors are RFC 7807 problem details.

## Calls

| Area | Calls | Role (read / write) | Details |
|---|---|---|---|
| Workflows | list (all, or one domain with `?preset=`), latest, revisions, one revision, diff, store | viewer / operator | [configs.md](configs.md), [datasets.md](datasets.md#the-domain) |
| Work | create, list, read, cancel, retry | viewer / operator | [work-and-leases.md](work-and-leases.md) |
| Runs | list, read with result, events | viewer | [runs.md](runs.md) |
| Rows | search, one row, histogram, series, numeric attributes | viewer | [row-queries.md](row-queries.md) |
| Summaries | list, totals | viewer | [summaries.md](summaries.md) |
| Categories | top values, totals | viewer | [categories.md](categories.md) |
| Measures | per value of one dimension, distribution, join | viewer | [measures.md](measures.md) |
| Overview | every workflow's baseline days, last 24 hours, terminals and rule numbers in one answer | viewer | [summaries.md](summaries.md) |
| Reports | a top-down report of whole UTC days against a comparison range | viewer | [reports.md](reports.md) |
| Workflow thresholds | the attention thresholds a workflow overrides | operator | [reports.md](reports.md) |
| Rules | list, totals, histogram, durations | viewer | [rules.md](rules.md) |
| Agents | list (with online state), read, create, disable, enable | viewer / admin | [auth.md](auth.md) |
| Credentials | list (prefix only), create (token shown once), revoke | admin | [auth.md](auth.md) |
| Audit | chain state, entries, resolve a broken chain | viewer / admin | [audit.md](audit.md) |
| Activity | `portal_actions`, by target or time | viewer | |
| Usage | report active time and actions; admins read who spent time where | viewer / admin | [usage.md](usage.md) |
| Me | the user's name and roles | viewer | |
| Sandbox | status, run a config on one upload or paste | operator | [sandbox.md](sandbox.md) |
| Dashboards | the user's dashboards, tile spec check | viewer | [dashboards.md](dashboards.md) |
| Saved filters | the user's named filters, replaced whole with `If-Match` | viewer | [saved-filters.md](saved-filters.md) |
| Assistant | each vertical's notes for the assistant (operators edit); ratings of answers (admins read) | viewer / operator / admin | [assistant.md](assistant.md) |
| Report documents | the user's written reports, replaced whole with `If-Match` | viewer | [report-documents.md](report-documents.md) |
| Workflow groups | the user's named sets of workflows, replaced whole with `If-Match` | viewer | [workflow-groups.md](workflow-groups.md) |
| Streams | run events, work changes (SSE) | viewer | [live-updates.md](live-updates.md) |

Lists are paged with `page` and `pageSize` (1 to 500, default 50) and share one shape:

```json
{"items":[ ... ],"page":1,"pageSize":50,"total":1234}
```

Health checks need no token: `/health/live` (the process answers) and `/health/ready` (the database answers and every migration is applied).

## OpenAPI

Three documents are generated from the code and served at `/openapi/{name}.json`:

| Document | For | Committed copy |
|---|---|---|
| `agent` | fbmcp-w | `docs/api/agent.openapi.json` |
| `ingest` | fbmcp-w and the JSON reporters | `docs/api/ingest.openapi.json` |
| `operator` | daph (its client is generated from it) | `docs/api/operator.openapi.json` |

Every operator call has an `operationId` and a tag. A test fails when a committed copy is stale; `FBMCPC_UPDATE_OPENAPI=1 dotnet test` rewrites them.

## Serving the portal

Two ways, chosen by settings:

- **Same origin.** `Portal:Path` points at the built Angular files. fbmcp-c serves them, and any path that is not an API path falls back to `index.html`. No CORS is needed.
- **Separate origin.** `Cors:Origins` lists the portal's origins. Only `/api/v1/` allows them; the agent and ingest APIs never do. `ETag` and `Location` are exposed to the browser.
