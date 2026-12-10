# Installing on Windows

fbmcp-c runs as a Windows service on Kestrel (no IIS), so long-polls and SSE streams stay under its own timeouts. The CI job `windows` (`.github/workflows/ci.yml`) installs PostgreSQL 17, runs every test, and installs and starts the published API as a service; it runs only on release tags `vX.Y.Z`.

## 1. PostgreSQL

Install PostgreSQL 17 or newer (it runs as a Windows service), then:

```sql
CREATE ROLE fbmcpc LOGIN PASSWORD '...';
CREATE DATABASE fbmcpc OWNER fbmcpc;
```

## 2. Publish and install the service

```bat
dotnet publish src\Fbmcp.Api -c Release -r win-x64 --self-contained -o C:\fbmcp-c
sc.exe create fbmcp-c binPath= "C:\fbmcp-c\Fbmcp.Api.exe" start= auto
sc.exe failure fbmcp-c reset= 86400 actions= restart/5000/restart/5000/restart/60000
```

Run it as a dedicated account that can read `C:\fbmcp-c`. The service reads its settings next to the program. It also needs `libzstd` (`zstd.dll` or `libzstd.dll`) where the loader finds it (`src/Fbmcp.Api.Core/Segments/Zstd.cs:23`).

## 3. Settings (`C:\fbmcp-c\appsettings.Local.json`)

```json
{
  "ConnectionStrings": { "Database": "Host=localhost;Database=fbmcpc;Username=fbmcpc;Password=..." },
  "Kestrel": { "Endpoints": { "Https": {
    "Url": "https://0.0.0.0:5443",
    "Certificate": { "Subject": "fbmcp.example.local", "Store": "My", "Location": "LocalMachine" } } } },
  "Auth": { "ServiceUrl": "https://auth.example.local", "ServiceSecret": "...", "Audience": "fbmcp-c" },
  "Cors": { "Origins": ["https://portal.example.local"] },
  "Portal": { "Path": "" }
}
```

- Keep the file readable by the service account only: it holds the database password.
- `Portal:Path` is the folder of the built portal, to serve it from the same origin; then `Cors:Origins` can stay empty.
- Every other setting and its default is in `src/Fbmcp.Api/appsettings.json`.

## 4. Migrations

Build a migration bundle where the SDK is, and run it before starting a new version:

```bat
dotnet ef migrations bundle --project src\Fbmcp.Api.Data --self-contained -r win-x64 -o efbundle.exe
efbundle.exe --connection "Host=localhost;Database=fbmcpc;Username=fbmcpc;Password=..."
```

Or set `Database:MigrateOnStartup` to `true`. `/health/ready` answers 503 while a migration is missing.

## 5. Keycloak

fbmcp-a is the Keycloak integration; see fbmcp-a's `docs/architecture.md` for the realm it needs. In the realm (for
example `fbmcp`):

1. Client `fbmcp-a`: confidential, standard flow off, a service account, and the client roles `viewer`, `operator`
   and `admin`. Give the service account `view-users` and `manage-users` of `realm-management`.
2. Client `fbmcp-portal`: public, standard flow with PKCE, the portal's redirect URIs, and an "Audience" mapper that
   puts `fbmcp-c` into the access token's `aud`. The token must carry `resource_access.fbmcp-a.roles`.
3. Give users the `fbmcp-a` client roles ([features/auth.md](features/auth.md)).

fbmcp-c only needs `Auth:ServiceUrl` and `Auth:ServiceSecret`; it never talks to Keycloak.

## 6. Connecting an agent

1. In the portal, create the agent with the instance's `instanceId`, and a token for it. The token is shown once.
2. On the agent's machine, set `FBMCP_API_TOKEN` to the token, and in `fbmcp.json` set `remote.enabled`, `remote.baseUrl` (`https://localhost:5443` when both run on one machine) and `remote.workflows`.
3. Give each workflow the two ingest reporters ([features/ingest.md](features/ingest.md)).
