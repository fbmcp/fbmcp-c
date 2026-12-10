# Workflow configs

fbmcp-c stores every revision of every workflow config. Agents only read them over the agent API, and only for the workflows they registered. People store them over the operator API (daph, fbmcp-admin) with the `operator` role. Code: `src/Fbmcp.Api.Core/Configs/`.

## Revisions and ETags

- Revisions count 1, 2, 3, ... per workflow. A stored revision never changes.
- The ETag is `"<workflowId>.<revision>"`, a quoted strong tag. It is computed, not stored.
- Workflow ids match `^[a-z0-9][a-z0-9_-]{0,63}$` (`src/Fbmcp.Api.Core/Ids.cs:48`).

## Storing a revision (`PUT`)

`ConfigService.PutAsync` (`src/Fbmcp.Api.Core/Configs/ConfigService.cs:78`):

1. No `If-Match` and no `If-None-Match: *`: 412.
2. Check the envelope (below). Errors: 400.
3. In one transaction, lock the `workflows` row (`SELECT ... FOR UPDATE`).
4. `If-None-Match: *` creates the first revision; it fails with 412 when one exists. `If-Match` must equal the latest ETag; otherwise 412.
5. Insert revision `latest + 1`. Two first revisions racing: the unique key makes one fail, and it gets 412.
6. Return the document with the new `ETag`.

A store records the signed-in user and writes `config.stored` to `portal_actions`. Revisions with `source = agent` come from older versions, when agents could push configs. That was removed: a config decides what every agent that runs the workflow does, so one agent's token must not be able to change it.

## The envelope

fbmcp-c checks the shape of a config, not its content (`src/Fbmcp.Api.Core/Configs/ConfigEnvelope.cs:26`). The agent runs the full checks with the native libraries when it pulls. So a newer fbmcp-w config passes without updating fbmcp-c.

| Rule | On failure |
|---|---|
| The config is a JSON object of at most `Configs:MaxConfigBytes` (1 MB). | Error |
| `id`, when present, is the string `{workflowId}`. | Error |
| `schemaVersion`, when present, is an integer of 1 or more. | Error |
| `schemaVersion` above `Configs:MaxSchemaVersion` (4). | Warning |
| `description` is a string or null. | Error |
| `extract`, `parse`, `report`, `bridge`, `terminal`, `summary`, `audit`, `categories`, `rules`, `dataset`, when present, are objects. `dataset` is described in [datasets.md](datasets.md). `categories` holds `entries` and `reporters`, as fbmcp-w's schema has it; fbmcp-w checks the entries. | Error |
| Any other top-level key. | Warning; kept. |
| No `http` reporter in `report.reporters` whose URL ends in `/ingest/rows`. | Warning |
| No `http` reporter in `summary.reporters` whose URL ends in `/ingest/summaries`. | Warning |
| `dataset.views`, when present, is a list of at most 20 views ("Views" below). | Error, per view and field |
| `revision` and `$schema` keys. | Removed. |

Warnings are stored with the revision and shown in the portal. Agents never see them. An invalid config is a 400 that
lists every error.

## Views

`dataset.views` are the charts a workflow's owners chose. The portal shows them in Explore when the workflow is picked,
over Explore's range, and anyone can pin one to a dashboard. Operators save them from the portal ("Save to workflow"),
which stores a new revision with `If-Match` like any other change.

A view is a tile spec ([dashboards.md](dashboards.md)) checked as the tile it becomes
(`src/Fbmcp.Api.Core/Configs/WorkflowViews.cs`):

- It has no `workflow` or `workflows`: it is the config's own.
- It has no `range`, `from` or `to`: it follows the portal's range.
- It shows this workflow's data, so it is not `attention`, `runs`, `agents`, `note` or `workflows`.
- `measure` is a `measure` field and `dimension` a `dimension` field (or `@source`) of the same dataset.
- `attr` is not a `personal` field.

```jsonc
"dataset": {
  "shape": "measurements",
  "fields": { "grade": "measure", "subject": "dimension" },
  "views": [
    { "kind": "measures", "title": "Average grade per subject", "measure": "grade", "dimension": "subject", "chart": "bar" },
    { "kind": "measureSpread", "title": "Spread of grades", "measure": "grade" }
  ]
}
```

## Operator calls

`/api/v1/workflows`: list, latest, revisions, one revision, `diff?from=&to=` (every JSON path whose value differs, with the old and new value), and `PUT /{id}/config` with the same ETag rules (role `operator`).
