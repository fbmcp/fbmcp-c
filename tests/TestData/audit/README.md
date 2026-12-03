# Audit test data

`fbmcp-w-trail.ndjson` is a real audit trail written by fbmcp-w's CLI (`fbmcp validate` three times and
`fbmcp workflow snapshot driver-logs`, on the example config), and checked by `fbmcp audit verify`.
It is data, not shared code: fbmcp-c's own chain check must accept every entry.
The HMAC key it was signed with is a test value and is not needed, because fbmcp-c does not check MACs
([docs/features/audit.md](../../../docs/features/audit.md)).
