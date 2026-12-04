# Licensing

fbmcp-c checks two offline licenses: its own (`fbmcp-c`) and the portal's (`daph`). Both are FBM1 tokens signed with Ed25519, as specified in fbmcp-l's README. Nothing is sent to a license server.

## Where the licenses come from

For each product the server reads every source below, checks each token, and keeps the usable one that runs longest. When none is usable, it keeps the first one it found, so the portal shows why (`src/Fbmcp.Api.Core/Licensing/LicenseService.cs:147`).

1. An upload by an admin (`PUT /api/v1/licenses/{product}`), stored in the `licenses` table.
2. `License:FbmcpCPath` or `License:DaphPath`: a file path.
3. `FBMCP_C_LICENSE` or `DAPH_LICENSE`: the token itself.
4. `FBMCP_C_LICENSE_FILE` or `DAPH_LICENSE_FILE`: a file path.
5. `<License:Dir>/fbmcp-c.lic` and `<License:Dir>/daph.lic`. `License:Dir` is `licenses` (next to the program) by default; the Docker image mounts `/licenses`.

The checks run at start and every `License:RefreshSeconds` (60), and right after an upload. Requests read the cached result only.

## What a missing or bad license blocks

| Product not usable | Agent API and `/ingest/*` | `/api/v1/*` | `/health/ready` |
|---|---|---|---|
| fbmcp-c | 403 | 402 | 503 |
| daph | works | 402 | works |

- The check runs after authorization (`src/Fbmcp.Api/Program.cs:133`). An anonymous caller gets 401, never the license state.
- `GET /api/v1/me` and everything under `/api/v1/licenses` work without licenses, so the portal can sign in and show its license page.
- The refusal is a problem document with `product` and `state` (`src/Fbmcp.Api/Licensing/LicenseEnforcement.cs:22`).
- In the warning windows (`ExpiringSoon`, `GracePeriod`) everything works. `/health/ready` reports Degraded, which still answers 200.

## Endpoints

| Call | Role | What it does |
|---|---|---|
| `GET /api/v1/licenses` | viewer | fbmcp-c's and daph's status, and each agent's fbmcp-w, fbme, fbmp and fbmdr status from its last registration. |
| `GET /api/v1/licenses/daph/token` | viewer | daph's token, so the portal can check its own signature in the browser. |
| `PUT /api/v1/licenses/{product}` | admin | Stores a token for `fbmcp-c` or `daph` (`src/Fbmcp.Api/Licensing/LicenseEndpoints.cs:82`). |

`PUT` refuses with 400 a token that can never work: bad format, unknown key, bad signature, revoked, another product, too old a major version, or expired past grace. A token that is only not valid yet is kept. The upload is logged in `portal_actions` as `license.updated` with the license id, customer and expiry, never the token.

## Agents

fbmcp-w sends `licenses` (`fbmcpW`, `fbme`, `fbmp`) when it registers. fbmcp-c stores it in `agents.licenses` and shows it in `GET /api/v1/agents` and `GET /api/v1/licenses`. fbmcp-c does not enforce the agents' licenses; each agent enforces its own.

## Clock checks

- A clock more than a day before the build time (`FbmcpBuildEpoch`, set at build) is clock skew.
- The server saves the latest time it has seen in `license_state` (`src/Fbmcp.Api.Core/Licensing/LicenseService.cs:197`). A clock more than a day behind that mark is clock skew. So setting the clock back does not revive an expired license.

## Keys

- fbmcp-c's keys come from `fbmcp-l/fbmcp-c/keys` (`PubKeys.Generated.cs`, generated).
- daph's keys are copied by hand from `fbmcp-l/daph/keys` into `src/Fbmcp.Api.Core/Licensing/DaphPubKeys.cs`. fbmcp-l exports daph's keys only as TypeScript.
- Every build trusts only these real keys (`LicenseKeys.Production`, `src/Fbmcp.Api.Core/Licensing/LicenseKeys.cs`). No build accepts fbmcp-l's test keys.
- The verifier's unit tests use fbmcp-l's golden vectors in `tests/TestData/licenses`. They read the test key from those files (`testPublicKeyHex`) and give it to the verifier themselves.
- The integration tests run the server with the real keys, like every build. They use real licenses issued to "fbmcp CI": `FBMCP_C_LICENSE` and `DAPH_LICENSE` (CI: GitHub secrets), else fbmcp-l's issued CI license next to this checkout (`../fbmcp-l/<product>/issued/fbmcp-ci.lic`). Without one, those tests fail and name the variable to set. The tests read the two variables once at start and clear them, so the test host takes its licenses only from its own folder or an upload.
- Expired cases use real licenses that expired in January 2026 (`tests/TestData/licenses/<product>.expired.lic`).
