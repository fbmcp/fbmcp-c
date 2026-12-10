# The control plane: tokens, polls and streams

The agent calls are small but frequent: every agent polls, renews leases and authenticates on every call. These tactics keep them cheap.

| Tactic | Effect |
|---|---|
| Token cache | A token's SHA-256 maps to its agent in a process-wide cache for 15 s (at most 4,096 entries). Revoking a token or disabling an agent evicts it at once. |
| `last_used_at` at most once a minute | No write on every call. |
| One statement per offer | Pick and mark the item in one `UPDATE ... WHERE work_id = (SELECT ... FOR UPDATE SKIP LOCKED)`. Concurrent pollers skip locked rows instead of waiting. |
| Partial indexes | (`status`, `workflow_id`, `created_at`) for polls; `lease_expires_at` where `status = 'claimed'` for expiry; `target_agent_id` where not null. |
| One statement per renew | `UPDATE ... RETURNING`; no read first. |
| Long-poll on a timer | One look per second for up to 60 s. It stops when the agent hangs up. |
| Bulk event insert | One `INSERT ... SELECT FROM unnest(...) ON CONFLICT DO NOTHING` for a whole batch. |
| Streams that sleep | Read up to 500 rows; wait a second only when nothing was new. |
| Logging without allocation | Source-generated log methods. |

Kestrel keeps connections alive for 3 minutes, so an agent's repeated polls reuse its connection.
