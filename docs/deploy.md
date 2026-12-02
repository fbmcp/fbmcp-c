# Installing and running fbmcp-c on Windows

Not verified on Windows yet: the code and the tests run on macOS ARM64 with PostgreSQL 18.
The CI job `windows` (.github/workflows/ci.yml) runs these steps on a GitHub Windows runner: PostgreSQL 17,
every test, and the published API installed and started as a Windows service.
Until it has passed once, treat the steps below as written, not proven.

## 1. PostgreSQL

1. Install PostgreSQL 17 or newer (the EDB installer). It runs as a Windows service.
2. Create the database and its owner:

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

Run it as a dedicated account that can read `C:\fbmcp-c`.

## 3. Settings (`C:\fbmcp-c\appsettings.Local.json`)

```json
{
  "ConnectionStrings": { "Database": "Host=localhost;Database=fbmcpc;Username=fbmcpc;Password=..." },
  "Kestrel": {
    "Endpoints": {
      "Https": {
        "Url": "https://0.0.0.0:5443",
        "Certificate": { "Subject": "fbmcp.example.local", "Store": "My", "Location": "LocalMachine" }
      }
    }
  },
  "Keycloak": { "Authority": "https://keycloak.example.local/realms/fbmcp", "Audience": "fbmcp-c", "ClientId": "fbmcp-c" },
  "Cors": { "Origins": ["https://portal.example.local"] },
  "Portal": { "Path": "" }
}
```

- Keep the file readable by the service account only: it holds the database password.
- `Portal:Path`: the folder of the built Angular portal, to serve it from the same origin (then `Cors:Origins` can stay empty).
- Retention, leases and the other settings and their defaults are in `appsettings.json` (docs/plan.md, sections 5.4 and 5.7).

## 4. Database migrations

Build a migration bundle where the SDK is, and run it on the server before starting a new version:

```bat
dotnet ef migrations bundle --project src\Fbmcp.Api.Data --self-contained -r win-x64 -o efbundle.exe
efbundle.exe --connection "Host=localhost;Database=fbmcpc;Username=fbmcpc;Password=..."
```

`/health/ready` answers 503 while a migration is missing.

## 5. Keycloak

In the realm (for example `fbmcp`):

1. Client `fbmcp-c`: the API. Add the client roles `viewer`, `operator` and `admin`.
2. Client `fbmcp-portal`: public client, standard flow with PKCE, redirect URIs of the portal.
   Add an "Audience" mapper that puts `fbmcp-c` into the access token's `aud`, and make sure the token
   carries `resource_access` (the default "roles" client scope does).
3. Give users the `fbmcp-c` client roles: `viewer` reads, `operator` also starts and cancels work and stores configs,
   `admin` also manages agents, tokens and audit chains.

## 6. Connecting an agent

1. In the portal (or `POST /api/v1/agents` and `POST /api/v1/agents/{id}/credentials`), create the agent with the
   instance's `instanceId`, and a token for it. The token is shown once.
2. On the agent's machine, set `FBMCP_API_TOKEN` to the token, and in `fbmcp.json` set `remote.enabled`,
   `remote.baseUrl` (`https://localhost:5443` when both run on one machine) and `remote.workflows`.
3. Give each workflow the two ingest reporters, so rows and summaries reach fbmcp-c (docs/plan.md 5.8):

   ```jsonc
   "report":  { "reporters": [ { "type": "http", "url": "https://localhost:5443/ingest/rows",
       "auth": { "type": "bearer", "token": "${env:FBMCP_API_TOKEN}" },
       "body": { "mode": "batch", "format": "template", "template": "{\"request\":{{request_index}},\"rows\":{{rows}}}" } } ] },
   "summary": { "reporters": [ { "type": "http", "url": "https://localhost:5443/ingest/summaries",
       "auth": { "type": "bearer", "token": "${env:FBMCP_API_TOKEN}" },
       "body": { "mode": "batch", "format": "template", "template": "{\"request\":{{request_index}},\"rows\":{{rows}}}" } } ] }
   ```

   Rows carry the columns fbmcp-w writes since its row-hash change (docs/plan.md 1.3); an older fbmcp-w without them is refused (400).
