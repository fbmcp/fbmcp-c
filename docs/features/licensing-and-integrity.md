# Licensing, Entitlements, and Runtime Integrity

`fbmcp-c` verifies commercial Ed25519 licenses offline, enforces product entitlements per endpoint, and checks runtime binary integrity.

## Offline License Verification

Implemented in `src/Fbmcp.Api.Core/Licensing/` (`LicenseService`, `LicenseVerifier`, `Ed25519Verifier`, `LicenseKeys`):

- Supports two server-managed products stored in `licenses` (`product IN ('fbmcp-c', 'daph')`): `fbmcp-c` and `daph`.
- Licenses can come from environment variables, license files, or the `licenses` table.
- Verification checks signature against embedded Ed25519 public keys, product match, major version, validity window (`nbf`/`exp`), revocation, and monotonic clock skew tracked in `license_state` (`FbmcpBuildEpoch` sets the build-time floor).
- States include `Valid`, `ExpiringSoon`, `GracePeriod` (usable), and non-usable states (`Missing`, `Invalid`, `Expired`, `NotYetValid`, `ClockSkew`, `Revoked`).
- `LicenseRefreshJob` loads licenses during `StartAsync` before requests are served and refreshes every `License:RefreshSeconds`.
- `LicenseHealthCheck` reports `/health/ready` as `Unhealthy` (`503`) when the `fbmcp-c` license is not usable, `Degraded` when in grace/expiring soon, and `Healthy` when valid.

## Endpoint Enforcement and Headless Mode

Implemented in `src/Fbmcp.Api/Licensing/LicenseEnforcement.cs` and `src/Fbmcp.Api/Program.cs`:

- Middleware `UseLicenseEnforcement()` runs after `UseAuthorization()`, so anonymous callers receive `401` rather than license state.
- **Agent and Ingest routes**: require a usable `fbmcp-c` license; return `403 Forbidden` (`application/problem+json`) otherwise.
- **Operator routes (`/api/v1/*`)**:
  - Standard mode: require both `fbmcp-c` and `daph` licenses; return `402 Payment Required` otherwise.
  - Headless monitoring mode (`Monitoring:Headless=true`): require only the `fbmcp-c` license.
- **Unlicensed endpoints**: `/api/v1/licenses/*` carry `AllowUnlicensed` metadata so operators can inspect status and upload new licenses while expired.
- **Entitlements**: `EntitlementPolicy` evaluates active tier (`Standard`, etc.) and feature flags (`bulkExport`, `liveSse`, `sandbox`, `workflowDiff`, `ingest.pipeline.enabled`). `GET /api/v1/system/entitlements` (requires `licenses.manage`, excluded from OpenAPI) returns the active tier, policy version, enabled domain count, daily quota, effective retention days, and feature flags.

## License API Endpoints

Mapped in `src/Fbmcp.Api/Licensing/LicenseEndpoints.cs`:

| Method | Path | Permission | Description |
| --- | --- | --- | --- |
| `GET` | `/api/v1/licenses` | `data.read` | Returns verified status for `fbmcp-c`, `daph`, and all registered agents' reported `fbmcp-w`/`fbme`/`fbmp`/`fbmdr` licenses. |
| `GET` | `/api/v1/licenses/daph/token` | `data.read` | Returns the raw `daph` license token for client-side verification in the browser (`null` if absent). |
| `PUT` | `/api/v1/licenses/{product}` | `licenses.manage` | Verifies and stores a new license token for `fbmcp-c` or `daph`. Refuses permanently invalid tokens (`400`), accepts `NotYetValid`/`ClockSkew` tokens, records a `license.updated` portal action (without logging the token), and triggers an immediate refresh. |

## Runtime Integrity and Release Hardening

- **Compile-time generator (`src/Fbmcp.Api.Integrity.Generators`)**: `IntegritySourceGenerator` masks the Ed25519 public keys from `PubKeys.Generated.cs` and `DaphPubKeys.cs` using `SHA256("fbmcp-c-vault|" + FbmcpBuildEpoch)` and emits `MaskedKeyVault` into `Fbmcp.Api.Core`. When `FbmcpIntegrityEnforce=true`, raw key source files are removed from compilation. `LicenseIntegrityAnalyzer` validates integrity invariants at build time.
- **Startup & background checks**: `StartupIntegrityVerifier.VerifyOnStartup` verifies the published files and optional portal directory at startup. `IntegrityHostedService` periodically checks `RuntimeSeal`; if `RuntimeSeal.IsHealthy` becomes `false`, `UseLicenseEnforcement` rejects requests with `503 Service Unavailable`.
- **Execution context proofs**: `ExecutionContextGate` receives proofs minted by `RuntimeSeal.MintProof(license)` in middleware and verifies them in core operations such as `IngestService`.
- **Post-publish hardening**: `scripts/harden.mjs` strips `.pdb` files from publish output, runs `tools/IlHardenTool`, and signs `integrity.json` with `INTEGRITY_SIGNING_KEY` (Ed25519). `scripts/verify-dist.mjs` verifies the signed distribution.
