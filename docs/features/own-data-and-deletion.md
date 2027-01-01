# Own Data and Deleted Accounts

Implemented in `src/Fbmcp.Api.Core/Leaving/Leaving.cs`. Both work only where `Accounts:Url` names `fbmcp-accounts`, which leads them. Other installations have no accounts that people made themselves.

## The Copy

| Method | Path | Permission | Description |
| --- | --- | --- | --- |
| `POST` | `/api/v1/own-data` | `account.manage` | Everything about the signed-in user, row by row. Only `fbmcp-gateway` may call it, and the sign-in must be of the last 15 minutes. |
| `GET` | `/api/v1/keeping-periods` | every signed-in user | How many days visits, changes and the use of the assistant are kept. |

`PortalOwnData` names every table: either it is in the copy, or the reason stands there why it holds nothing about the user. A test fails when a table is missing in the list.

In the copy are the user's boards, whom they share them with, the boards that others share with them, reports, workflow groups, saved filters, ratings and use of the assistant, what they changed, and their visits.

## A Deleted Account

`PortalLeaver` calls the database function `fbmcpc_forget_person`. In one transaction it

- deletes the user's boards, shares, reports, groups, filters, ratings and visits,
- keeps the tokens that the assistant used, added to the row of nobody in particular, because they count for the month,
- keeps the activity log and the history of workflows and work, without the user's id and name.

The service learns from `fbmcp-accounts` whom to forget. When it starts, it also removes the people who left lately, in case the database came from a backup.

## What Stays

The audit trail of the agents (`audit_entries`) holds what the agents signed, and cannot be changed without breaking the signatures. Where an agent recorded the name of a member of staff, the name stays until `Retention:AuditDays` is over. Accounts of staff cannot be deleted by themselves.
