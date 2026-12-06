# Portal usage

Admins can see how long each user was active in daph, where, and what they did there. The browser reports it; fbmcp-c stores it. Code: `src/Fbmcp.Api.Core/Portal/UsageService.cs`, `src/Fbmcp.Api/Operator/UsageEndpoints.cs`.

## What is recorded

One row per event in `usage_events` (`docs/database.md`):

- **view**: active seconds on a `page` (`overview`, `explore`, `dashboards`, `runs`, `settings`, `usage`, ...) and its `section` (a tab or view, such as `flows` or `agents`). Only time the user was active counts: the tab must be visible and the user must have moved, clicked, scrolled or typed in the last minute.
- **action**: a `name` such as `filter.changed` or `run.cancelled`, with an optional `target` (a workflow, rule or dashboard id).

Never recorded: URLs, query strings, field values, search text, keystrokes. Every value is checked against a fixed pattern when it arrives. Events older than 7 days or more than 5 minutes ahead are refused. `Retention:UsageDays` (365) deletes old rows ([retention.md](retention.md)).

## API

| Call | Role | What |
|---|---|---|
| `POST /api/v1/usage` | viewer | A batch of up to 100 events with the browser's `sessionId`. 204, or 400 with the first bad field. |
| `GET /api/v1/usage?from&to&userId` | admin | Totals, per user, per page and section, per day (UTC), actions, and (with `userId`) that user's 50 latest sessions. Default range: 30 days; at most 366. |

The portal reports usage as the signed-in user, so a user cannot report for another one.
