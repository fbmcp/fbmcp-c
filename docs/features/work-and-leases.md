# Work and leases

A work item is a run a portal user asks for: a workflow, optional revision, archive paths on the agent's machine, `sets` overrides, and optionally one target agent. Agents long-poll for items, claim one, and hold it with a lease. Code: `src/Fbmcp.Api.Core/Work/WorkService.cs`.

## States

```
pending ──claim──► claimed ──run.result──► finished
   │                  │
   │ cancel           ├─ cancel ─► cancel_requested (agent stops at next renew)
   ▼                  └─ lease expired ─► pending (again)  or  abandoned (at max attempts)
cancelled
```

## Create (`POST /api/v1/work`, role `operator`)

- The workflow must have a revision; a `targetAgentId` must exist.
- `requestId` makes creation idempotent: the same `requestId` returns the earlier item.
- `requestedBy` comes from the token fbmcp-a checked, never from the body.
- `workId` is a new ULID unless the caller gives one.
- `maxAttempts` comes from `Work:MaxAttempts` (3).

## Poll (`GET /agents/{agentId}/work?wait=N`)

`TryOfferAsync` (`WorkService.cs:127`) runs one SQL statement: pick the oldest `pending` item whose workflow is in the agent's registered `workflows`, that is not targeted at another agent, not offered to another agent right now, and below `max_attempts`. Items already offered to this agent come first. `FOR UPDATE SKIP LOCKED` keeps two pollers from getting the same item. The item is marked `offered_to` this agent for `Work:OfferSeconds` (60).

When nothing is found, the poll looks again every `Work:PollCheckMilliseconds` (1000) until `wait` runs out, then answers 204. When the agent hangs up, the poll stops.

## Claim (`POST /work/{workId}/claim`)

In a transaction with the row locked (`WorkService.cs:148`):

- A pending item, or a claimed item whose lease expired, goes to `claimed` with a new `lease_id`, `lease_expires_at = now + Work:LeaseSeconds` (60), and `attempts + 1`.
- The same agent claiming again (a retry) gets a fresh lease and no extra attempt.
- Held by another agent, targeted at another agent, offered to another agent, finished, or out of attempts: 409. Unknown: 404.

## Renew (`POST /work/{workId}/lease`)

One `UPDATE` extends the lease when the agent, `lease_id` and a live lease match. The answer carries `cancelRequested`. Otherwise 409.

## Expiry

`LeaseExpiryJob` runs `ExpireLeasesAsync` every `Work:ExpiryCheckSeconds` (10). An expired claimed item returns to `pending`, offered first to its last claimer so it can re-send a result it could not deliver; at `max_attempts` it becomes `abandoned`.

## Cancel and retry (operator API)

- Cancel: `pending` becomes `cancelled`; `claimed` sets `cancel_requested`, which the agent reads at its next renew.
- Retry: an `abandoned` or `cancelled` item is copied into a new pending item.

Every change sets `updated_at`, which drives the portal's work stream ([live-updates.md](live-updates.md)).
