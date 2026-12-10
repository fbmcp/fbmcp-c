# Workflow configs

fbmcp-c stores every revision of every workflow config. Agents read them over the agent API, only for the workflows they registered. People store them over the operator API with the `operator` role.

## Revisions and ETags

- Revisions count 1, 2, 3, ... per workflow. A stored revision never changes.
- The ETag is `"<workflowId>.<revision>"`, a quoted strong tag; it is computed, not stored.
- Workflow ids match `^[a-z0-9][a-z0-9_-]{0,63}$`.

## Storing a revision (`PUT`)

1. No `If-Match` and no `If-None-Match: *`: 412.
2. Check the envelope (below); errors are 400.
3. In one transaction, lock the `workflows` row.
4. `If-None-Match: *` creates the first revision and fails with 412 when one exists. `If-Match` must equal the latest ETag; otherwise 412.
5. Insert revision `latest + 1`; two first revisions racing make one fail with 412.
6. Return the document with the new `ETag`.

A store records the signed-in user and writes `config.stored` to `portal_actions`.

## The envelope

fbmcp-c checks the shape of a config, not its content. The agent runs the full checks with the native libraries when it pulls, so a config from a newer agent passes without updating fbmcp-c.

| Rule | On failure |
|---|---|
| The config is a JSON object of at most `Configs:MaxConfigBytes` (1 MB) | Error |
| `id`, when present, is the string `{workflowId}` | Error |
| `schemaVersion`, when present, is an integer of 1 or more | Error |
| `schemaVersion` above `Configs:MaxSchemaVersion` (4) | Warning |
| `description` is a string or null | Error |
| `extract`, `parse`, `report`, `bridge`, `terminal`, `summary`, `audit`, `categories`, `rules`, `dataset`, when present, are objects | Error |
| Any other top-level key | Warning; kept |
| No `http` reporter in `report.reporters` whose URL ends in `/ingest/rows` | Warning |
| No `http` reporter in `summary.reporters` whose URL ends in `/ingest/summaries` | Warning |
| `dataset.views`, when present, is a list of at most 20 views | Error, per view and field |
| `revision` and `$schema` keys | Removed |

Warnings are stored with the revision and shown in the portal; agents never see them. An invalid config is a 400 that lists every error.

## Views

`dataset.views` are the charts a workflow's owners chose. The portal shows them in Explore and anyone can pin one to a dashboard. Operators save them from the portal, which stores a new revision with `If-Match`.

A view is a tile spec ([dashboards.md](dashboards.md)) checked as the tile it becomes:

- It has no `workflow`, `workflows`, `range`, `from` or `to`: it follows the config and the portal's range.
- It shows this workflow's data, so it is not `attention`, `runs`, `agents`, `note` or `workflows`.
- `measure` and `dimension` name fields of the same dataset.
- `attr` is not a personal field.

## Operator calls

`/api/v1/workflows`: list, latest, revisions, one revision, `diff?from=&to=` and `PUT /{id}/config` (role `operator`).
