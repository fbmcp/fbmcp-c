# Separate Users

`Access:SeparateUsers` (`AccessOptions`, default `false`) is for an installation whose users are strangers to each other. With the default, users work together: they share dashboards and reports and see the installation's activity.

## Whose data each call answers with

`src/Fbmcp.Api/Hosting/RouteAudiences.cs` lists every `/api/v1` call by its operation id under one of three audiences:

| Audience | Meaning | With separate users |
| :--- | :--- | :--- |
| `Shared` | The installation's data, the same for every signed-in user. | Unchanged. |
| `Own` | The caller's own data. | Unchanged; the services below limit it to the owner. |
| `Staff` | Other users, or how the installation works. | Also needs the `operator` role. Calls that need `admin` still do. |

`RouteAudiences.KeepStaffCalls` adds the `operator` policy to the staff calls at startup. A call that is not listed counts as a staff call. `SeparateUsersTests.Every_call_is_listed_with_its_audience` fails until a new call is listed.

## Dashboards and reports

- A dashboard is found only by its owner. Every other user, operators and admins included, gets `404`.
- `visibility: "everyone"` and a non-empty list of shares are refused with `400`.
- Dashboards and reports that were shared before the setting was switched on are read as private.
- A report document is found by its owner. Automatic reports with visibility `everyone` stay readable by all users.

## What customers do not see

`RouteAudiences.HidesStaff` is true for a user without the `operator` or `admin` role. For them:

| Answer | Left out |
| :--- | :--- |
| Work items, and `/stream/work` | `requestedBy`, `archives`, `setNames` |
| `GET /workflows/{id}` | `updatedBy`, `agentId`, `warnings`, and every part of the config except `description`, `categories`, `summary` and `dataset` |
| `GET /workflows` | `source` |
| `GET /runs/{runId}` | `result` |
| Agents | `host`, `fbmcpVersion`, the native versions and `licenses` |
| `GET /licenses` | The agents' rows |
| Assistant prompts and report schedules | `updatedBy` |

## Without monitoring

`Monitoring:Enabled` (`MonitoringOptions`, default `true`) switches the monitoring parts. With `false`, the alert, silence, notification, monitoring status, change event, trace and topology calls and `/stream/alerts` are not mapped (`404` for every role), and `AlertEvaluatorJob` does not run. `Alerts:Enabled` stops only the evaluator.
