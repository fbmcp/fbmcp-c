# Installing and running fbmcp-c on Windows

Not verified on Windows yet: the code and the tests run on macOS ARM64 with PostgreSQL 18 and pgvector 0.8.
The CI job `windows` (.github/workflows/ci.yml) runs these steps on a GitHub Windows runner: PostgreSQL 17,
pgvector built from source, every test, and the published API installed and started as a Windows service.
Until it has passed once, treat the steps below as written, not proven.

## 1. PostgreSQL with pgvector

1. Install PostgreSQL 17 or newer (the EDB installer). It runs as a Windows service.
2. Build and install pgvector (it has no Windows installer of its own). In an "x64 Native Tools Command Prompt for VS":

   ```bat
   set "PGROOT=C:\Program Files\PostgreSQL\17"
   git clone --branch v0.8.1 https://github.com/pgvector/pgvector.git
   cd pgvector
   nmake /F Makefile.win
   nmake /F Makefile.win install
   ```

3. Create the database and its owner:

   ```sql
   CREATE ROLE fbmcpc LOGIN PASSWORD '...';
   CREATE DATABASE fbmcpc OWNER fbmcpc;
   ```

   The first migration runs `CREATE EXTENSION vector` and `pg_trgm`; it fails with a clear message when pgvector is missing.

## 2. Publish and install the service

```bat
dotnet publish src\Fbmcp.Api -c Release -r win-x64 --self-contained -o C:\fbmcp-c
sc.exe create fbmcp-c binPath= "C:\fbmcp-c\Fbmcp.Api.exe" start= auto
sc.exe failure fbmcp-c reset= 86400 actions= restart/5000/restart/5000/restart/60000
```

Run it as a dedicated account that can read `C:\fbmcp-c` and the model folder.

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
  "Portal": { "Path": "" },
  "Embeddings": { "ModelPath": "models\\all-minilm-l6-v2" }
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

## 6. The embedding model

A relative `ModelPath` is read next to the program (the service starts in `System32`). Each GitHub release has the
model as its own asset, `fbmcp-c-<version>-model-all-minilm-l6-v2.zip`: unzip it into `C:\fbmcp-c` and it lands in
`models\all-minilm-l6-v2`, the `ModelPath` of section 3. Or download `all-MiniLM-L6-v2` in ONNX form (for example from the `sentence-transformers/all-MiniLM-L6-v2` repository:
`onnx/model.onnx` and `vocab.txt`) into the `Embeddings:ModelPath` folder, as `model.onnx` and `vocab.txt`.
Without a model, everything works except similar-meaning search; rows still get their embedding texts and are
indexed once a model is set. Changing the model later: put the new one in another folder, set `ModelPath` and a new
`ModelId`; it indexes in the background and takes over when complete (docs/plan.md 5.9).

## 7. Connecting an agent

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

   Rows carry the hash columns fbmcp-w writes since its row-hash change (docs/plan.md 1.3); an older fbmcp-w without them is refused (400).
