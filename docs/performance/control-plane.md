# The control plane: tokens, polls and streams

The agent calls are small but frequent: every agent polls, renews leases and authenticates on every call. These tactics keep them cheap.

| Tactic | Where | Effect |
|---|---|---|
| Token cache | `CredentialService.AuthenticateAsync` (`src/Fbmcp.Api.Core/Agents/CredentialService.cs:66`) | A token's SHA-256 maps to its agent in a process-wide cache for 15 s (at most 4,096 entries). Revoking a token or disabling an agent evicts it at once. |
| `last_used_at` at most once a minute | `CredentialService.cs:82` | No write on every call. |
| One statement per offer | `WorkService.TryOfferAsync` (`src/Fbmcp.Api.Core/Work/WorkService.cs:127`) | Pick and mark the item in one `UPDATE ... WHERE work_id = (SELECT ... FOR UPDATE SKIP LOCKED)`. Concurrent pollers skip locked rows instead of waiting. |
| Partial indexes | `src/Fbmcp.Api.Data/FbmcpDbContext.cs:97` | (`status`, `workflow_id`, `created_at`) for polls; `lease_expires_at` where `status = 'claimed'` for expiry; `target_agent_id` where not null. |
| One statement per renew | `WorkService.RenewAsync` (`WorkService.cs:185`) | `UPDATE ... RETURNING`; no read first. |
| Long-poll on a timer | `WorkService.PollAsync` (`WorkService.cs:106`) | One look per second for up to 60 s, with `Task.Delay` on the injected clock. It stops when the agent hangs up. |
| Bulk event insert | `RunService.PostEventsAsync` (`src/Fbmcp.Api.Core/Runs/RunService.cs:80`) | One `INSERT ... SELECT FROM unnest(...) ON CONFLICT DO NOTHING` for a whole batch. |
| Streams that sleep | `StreamEndpoints` (`src/Fbmcp.Api/Operator/StreamEndpoints.cs:42`) | Read up to 500 rows; wait a second only when nothing was new. |
| Logging without allocation | `src/Fbmcp.Api/Jobs/Jobs.cs` | `[LoggerMessage]` source-generated log methods. |

Kestrel keeps connections alive for 3 minutes (`src/Fbmcp.Api/Program.cs:43`), so an agent's repeated polls reuse its connection.
