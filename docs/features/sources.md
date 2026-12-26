# Sources: read leases and cursors

A workflow may read an API, a database or a plug (a program that fetches one website's data) instead of archives (fbmcp-w's `source` section). fbmcp-w reads it; fbmcp-c stores the rows as for any run. fbmcp-c also keeps, per workflow:

- **The cursor**: where the last complete read ended. The next run reads only newer records.
- **The read lease**: which run reads the source now. No two runs read the same source at once, even two processes of one agent, so no row is stored twice.

Both live in the `source_cursors` table, one row per workflow.

## A run of a source workflow

```mermaid
sequenceDiagram
  participant W as fbmcp-w run
  participant C as fbmcp-c
  W->>C: POST /workflows/{id}/source/lease {runId}
  C-->>W: lease + stored cursor (or 409: another run reads it)
  loop while reading
    W->>C: rows (segments)
    W->>C: POST .../source/lease again, at a third of leaseSeconds
  end
  alt the run succeeded
    W->>C: PUT /workflows/{id}/source/cursor {runId, fingerprint, cursor, rows}
    C-->>W: 204, or 409 until every row is stored
  else failed or cancelled
    W->>C: DELETE /workflows/{id}/source/lease?runId=
  end
```

## The agent calls

| Call | What fbmcp-c does |
|---|---|
| `POST /workflows/{id}/source/lease` | Gives the run the lease for `Sources:LeaseSeconds` (300) and returns the stored cursor. 409 while another run holds an unexpired lease, whatever its agent: `fbmcp run` next to `fbmcp serve` is a second process with the same agent id. A repeat by the holding run renews it. After a crash the source waits at most until the lease expires. |
| `DELETE /workflows/{id}/source/lease?runId=` | Ends the run's lease. A repeat, or a run that does not hold it, changes nothing. |
| `PUT /workflows/{id}/source/cursor` | Stores `{fingerprint, cursor}` and ends the lease. With `rows`, only once the run has that many stored rows (409 until then; the agent retries). 412 when the run no longer holds the lease. A repeat of a stored save answers 204. Run ids are not compared: agents' clocks differ, and the lease already orders the reads, so the holder's cursor is never behind the stored one. |

Every call checks that the agent registered the workflow (else 403) and that the workflow's latest config has a `source` (else 400).

- **The fingerprint** is a hash the agent makes of what the source reads. fbmcp-c stores it as given. The agent ignores a cursor of another fingerprint, so a changed source reads from the beginning.
- **The cursor** is the opaque token of the reading library or plug, at most 4 MB. It may hold record ids.
- **A lost lease** means the run read for longer than its lease without renewing, and another agent started a read from the old cursor. The first run's rows stay, and its cursor is not stored; some records may be read twice.

## Operators

| Call | Role | What it does |
|---|---|---|
| `GET /api/v1/workflows/{id}/source` | operator | The stored cursor, fingerprint, the run and agent that stored it, and the current lease. 404 before the first read. Operators only, because a cursor may hold record ids. |
| `DELETE /api/v1/workflows/{id}/source/cursor` | operator | Forgets the cursor: the next run reads the whole source again. Logged as `source.cursor.reset`. 404 when there is none; 409 while a read holds the lease, because its save would put a cursor back. |

`GET /api/v1/workflows` gives each workflow's `source`: `api`, `db`, `plug`, or null for a workflow that reads archives. daph uses it to leave out the archive fields and to show the source panel.

Agents report the states of their fbma and fbmq licenses (`licenses.fbma`, `licenses.fbmq`). Both are optional: an agent without them still runs every archive workflow.

## Work and run results

- `POST /api/v1/work` for a source workflow takes no `archives` (400 when given); for any other workflow at least one is still required.
- `POST /ingest/runs` keeps the run report's `source` block in `runs.result`: `kind`, `name`, `status`, `httpStatus`, `pages`, `requests`, `bytes`, `recordsSeen`, `recordsOld`, `recordsMatched`, `badTimes`, `resumed`, `cursorSaved` and `more` (a plug has more to fetch and runs again at once). Other keys are dropped.

Related: [agent-api.md](agent-api.md), [work-and-leases.md](work-and-leases.md), [runs.md](runs.md), [configs.md](configs.md).
