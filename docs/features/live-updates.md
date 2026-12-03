# Live updates

The portal follows runs and work items as they change, through Server-Sent Events. Code: `src/Fbmcp.Api/Operator/StreamEndpoints.cs`. Role: `viewer`.

| Stream | Sends | Event id | Ends |
|---|---|---|---|
| `GET /api/v1/stream/runs/{runId}` | Each run event, as event type `run-event` | The event's `seq` | After `run.result` |
| `GET /api/v1/stream/work` | Each changed work item, as event type `work` | The item's `updated_at` (ISO 8601) | When the client leaves |

## How it works

- Each stream reads the database: up to 500 new rows at a time, then waits one second when there was nothing new (`StreamEndpoints.cs:42`).
- On reconnect, the client sends `Last-Event-ID`. The run stream starts after that seq; the work stream after that time. So a reconnect loses nothing.
- Without `Last-Event-ID`, the run stream starts at the first event and the work stream at "now".
- Because the database is the only shared state, the streams work with one fbmcp-c instance or several.

The browser's `EventSource` cannot send an `Authorization` header. The portal reads these streams with `fetch` instead, so the token never goes into a URL.

Example of one run event on the wire:

```
event: run-event
id: 9
data: {"seq":9,"type":"run.result","time":"2026-11-30T10:00:42Z","data":{"status":"succeeded", ...}}
```
