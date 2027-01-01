# Database Accounts and Row Rules

The program uses two PostgreSQL accounts, and neither owns a table. PostgreSQL's row rules keep the rows of each user apart, in addition to the checks in the code. The library behind it is `Fbmcp.Auth.Database` in `fbmcp-a`.

| Account | Setting | Used for |
| --- | --- | --- |
| Users' | `ConnectionStrings:Database` | Requests of signed-in users |
| Workers' | `ConnectionStrings:Worker` | Agents, ingest, background jobs, and the few calls below |
| Owner | `ConnectionStrings:Migrations` | Only the setup step: the program with the argument `migrate` |

The setup step also needs `Database:UserAccount`, `Database:WorkerAccount`, and the same `Access:SeparateUsers` as the program, because the rules depend on it.

## Rows of Users

`src/Fbmcp.Api.Core/DatabaseRules.cs` names every table. A request finds only these rows in the tables that belong to users:

| Table | Rows a user gets |
| --- | --- |
| `dashboards` | Their own. Without separate users also those for everyone and those shared with them, which they may change when they were given that. |
| `dashboard_shares` | Those of their own dashboards. Without separate users also those given to them. |
| `workflow_groups`, `saved_filters` | Their own |
| `report_documents` | Their own, and the automatic ones for everyone. Without separate users also other users' reports for everyone. |
| `assistant_feedback` | None; they can only add their own |
| `assistant_usage`, `assistant_reservations` | None. The count of a user's tokens is kept by the workers' account, so that no user's request can lower it. |
| `usage_events`, `portal_actions` | Their own; they can only add to them |

`dashboard_shares.owner_id` is filled in by a trigger and kept equal to the dashboard's owner by a foreign key.

## Tables of the Installation

They have no owner, but each account gets only what it needs. The users' account can read what agents deliver (runs, rows, rollups) and cannot change it. It cannot change the audit log.

Three functions run with the owner's rights, because only the owner can do this to a table. Only the workers' account may call them: `fbmcpc_add_month` and `fbmcpc_drop_month` add and remove the partitions of a month, and `fbmcpc_analyze_rows` refreshes PostgreSQL's statistics.

## Requests With the Workers' Account

- The agent and ingest calls, which an agent's token opens, and `/internal/v1/assistant-usage`, which a secret opens.
- Activity and usage of all users, the assistant's budget, the list of feedback, and producing an automatic report. Each needs a permission that only operators or admins have.
- Three pieces of work inside a user's request: storing uploaded files, checking licenses, and deleting an automatic report.

`DatabaseRulesTests` lists the files that ask for this account.
