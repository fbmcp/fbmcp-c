# Separate Users

`Access:SeparateUsers` (`AccessOptions`, default `false`) is for an installation whose users are strangers to each other. With the default, users work together: they share dashboards and reports and see the installation's activity.

## Which calls customers have

A viewer of such an installation is a customer. `Permissions.Of` in `fbmcp-a` leaves `operations.read` and `users.search` out of a customer's permissions, so the calls about how the installation runs, its agents, work items and runs among them, answer `403`. The calls with `data.read` (the same data for every signed-in user) and `own.manage` (the caller's own data) stay. `src/Fbmcp.Api/Hosting/RoutePermissions.cs` names the permission of every call ([auth-and-rbac.md](./auth-and-rbac.md)).

## Dashboards and reports

- A dashboard is found only by its owner. Every other user, operators and admins included, gets `404`.
- `visibility: "everyone"` and a non-empty list of shares are refused with `400`.
- Dashboards and reports that were shared before the setting was switched on are read as private.
- A report document is found by its owner. Automatic reports with visibility `everyone` stay readable by all users.

The database enforces the same: with this setting the row rules give a user only their own dashboards, and only their own reports and the automatic ones ([database-accounts.md](./database-accounts.md)). The setup step needs the same value of the setting as the program.

## What customers do not see

`RoutePermissions.HidesStaff` is true for a user without `operations.read`. For them:

| Answer | Left out |
| :--- | :--- |
| `GET /workflows/{id}` | `updatedBy`, `agentId`, `warnings`, and every part of the config except `description`, `categories`, `summary` and `dataset` |
| `GET /workflows` | `source` |
| `GET /licenses` | The agents' rows |
| Assistant prompts and report schedules | `updatedBy` |

## Without monitoring

`Monitoring:Enabled` (`MonitoringOptions`, default `true`) switches the monitoring parts. With `false`, the alert, silence, notification, monitoring status, change event, trace and topology calls and `/stream/alerts` are not mapped (`404` for every role), and `AlertEvaluatorJob` does not run. `Alerts:Enabled` stops only the evaluator.
