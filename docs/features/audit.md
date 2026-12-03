# Audit copy and chain check

Each fbmcp-w agent writes an audit trail: one JSON entry per line, each holding the hash of the previous one. The agent ships its entries to `POST /audit/batches`. fbmcp-c keeps an off-machine copy and checks the hash chain, so a changed or missing entry on the agent's machine shows up. Code: `src/Fbmcp.Api.Core/Audit/AuditChainService.cs`.

## The chain

Written in fbmcp-c from fbmcp-w's documented format (no shared code):

- **Canonical form**: the entry without `hash` and `mac`, object keys sorted ordinally at every level, no whitespace, non-ASCII characters not escaped (`src/Fbmcp.Api.Core/Json/CanonicalJson.cs`).
- **`hash`** = lowercase hex SHA-256 of the canonical form.
- **`prevHash`** = the previous entry's `hash`; seq 1 chains to 64 zeros.
- The `mac` is kept in the copy but not checked: its key stays on the agent's machine.

## Accepting a batch

`AcceptAsync` (`AuditChainService.cs:21`) locks the agent's `audit_chains` row and walks the entries in seq order:

| Entry | What happens |
|---|---|
| Seq already verified, same hash | Ignored (a resend). |
| Seq already verified, different hash | The chain is marked broken at that seq. |
| Next seq, hash and `prevHash` correct | Stored; `verified_through_seq` and `last_hash` move on. |
| Next seq, content or link wrong | The chain is marked broken at that seq; nothing after it is stored. |
| A gap (seq too high) | Stops; the agent re-sends from `acceptedThroughSeq`. |

The answer is `{"acceptedThroughSeq": n}`. A broken chain stays broken until an admin resolves it (`POST /api/v1/audit/{agentId}/resolve`); checking then goes on from the last good entry.

## Storage

- The copy is in `audit_entries`, append-only by trigger ([../database.md](../database.md)). `raw` is text: jsonb would reorder keys and change number text, and the chain is over exact bytes.
- `type`, `time`, `run_id` and `actor` are copied out of the entry for search.
- `audit_chains.last_hash` stays when retention deletes old entries, so new entries still chain.

## Tests

`tests/TestData/audit/fbmcp-w-trail.ndjson` is a real trail written by fbmcp-w. Every entry must chain, and changed copies must fail at the right seq (`tests/Fbmcp.Api.Tests/CoreTests.cs:22`).

## Operator calls

`GET /api/v1/audit/chains` (chain state per agent), `GET /api/v1/audit/{agentId}/entries` (by run, type or time), and `POST /api/v1/audit/{agentId}/resolve` (role `admin`, recorded in `portal_actions`).
