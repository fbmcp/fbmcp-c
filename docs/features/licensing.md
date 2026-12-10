# Licensing

fbmcp-c checks two offline licenses: its own (`fbmcp-c`) and the portal's (`daph`). Both are FBM1 tokens signed with Ed25519, as specified by fbmcp-l. Nothing is sent to a license server.

## Where the licenses come from

For each product the server reads every source below, checks each token, and keeps the usable one that runs longest. When none is usable, it keeps the first one found, so the portal shows why.

1. An admin upload (`PUT /api/v1/licenses/{product}`), stored in `licenses`.
2. `License:FbmcpCPath` or `License:DaphPath`: a file path.
3. `FBMCP_C_LICENSE` or `DAPH_LICENSE`: the token itself.
4. `FBMCP_C_LICENSE_FILE` or `DAPH_LICENSE_FILE`: a file path.
5. `<License:Dir>/fbmcp-c.lic` and `<License:Dir>/daph.lic`. `License:Dir` is `licenses` next to the program by default; the Docker image mounts `/licenses`.

The checks run at start, every `License:RefreshSeconds` (60), and right after an upload. Requests read the cached result only.

## What a missing or bad license blocks

| Product not usable | Agent API and `/ingest/*` | `/api/v1/*` | `/health/ready` |
|---|---|---|---|
| fbmcp-c | 403 | 402 | 503 |
| daph | works | 402 | works |

- The check runs after authorization, so an anonymous caller gets 401, never the license state.
- Everything under `/api/v1/licenses` works without licenses.
- The refusal is a problem document with `product` and `state`. In the warning windows (`ExpiringSoon`, `GracePeriod`) everything works; `/health/ready` reports Degraded, which still answers 200.

## Endpoints

| Call | Role | What it does |
|---|---|---|
| `GET /api/v1/licenses` | viewer | fbmcp-c's and daph's status, and each agent's library licenses from its last registration |
| `GET /api/v1/licenses/daph/token` | viewer | daph's token, so the portal can check its signature |
| `PUT /api/v1/licenses/{product}` | admin | Stores a token for `fbmcp-c` or `daph` |

`PUT` refuses with 400 a token that can never work: bad format, unknown key, bad signature, revoked, another product, too old a major version, or expired past grace. A token that is only not valid yet is kept. The upload is logged as `license.updated` with the license id, customer and expiry, never the token.

## Agents and clock

- The agent sends its `licenses` when it registers. fbmcp-c stores and shows them but does not enforce them; each agent enforces its own.
- A clock more than a day before the build time is clock skew.
- The server saves the latest time it has seen in `license_state`. A clock more than a day behind that mark is clock skew, so setting the clock back does not revive an expired license.

## Keys

fbmcp-c's keys come from fbmcp-l's `fbmcp-c` keys; daph's are copied by hand from fbmcp-l's `daph` keys. Every build trusts only these real keys.
