# Workflow Sandbox

The workflow sandbox executes a candidate workflow configuration against uploaded sample files or pasted text in an isolated child `fbmcp-w` process without storing any data in PostgreSQL (`src/Fbmcp.Api.Core/Sandbox/SandboxService.cs`, `src/Fbmcp.Api/Operator/SandboxEndpoints.cs`).

## Execution Model and Isolation

- Disabled by default (`Sandbox:Enabled = false`) until a `fbmcp-w` binary (`Sandbox:FbmcpWPath`, default `fbmcp-w/fbmcp.exe`; on Linux/macOS a `.exe` path automatically falls back to the extensionless binary) and its instance config (`Sandbox:InstanceConfig`, default `fbmcp-w/fbmcp.json`) are installed.
- Each run executes `fbmcp sandbox` inside a dedicated temporary directory under `Sandbox:TempDir` (or `<system temp>/fbmcp-c-sandbox`), which is deleted immediately after the process exits.
- On API startup, `SandboxService.Sweep()` removes any leftover run directories from a prior crash.
- No database rows, audit records, or log lines containing input text are persisted. Native crashes, hangs, or memory spikes terminate only the child process.

## Resource Guardrails

| Setting | Default | Behavior |
| --- | --- | --- |
| `Sandbox:MaxUploadBytes` | `5,242,880` (5 MB) | Maximum uploaded file size. |
| `Sandbox:MaxPasteChars` | `5,242,880` | Maximum pasted text length in characters. |
| `Sandbox:TimeoutSeconds` | `10` | Kills the child process if exceeded (`SandboxOutcome.Timeout`). |
| `Sandbox:MaxMemoryMb` | `1024` | Kills the child process if working set exceeds limit (`SandboxOutcome.MemoryLimit`). |
| `Sandbox:MaxDiskMb` | `256` | Kills the child process if its run folder exceeds limit (`SandboxOutcome.DiskLimit`). |
| `Sandbox:MaxDetail` | `5000` | Maximum detail lines, rows, and rule rows returned. |
| `Sandbox:MaxRecords` | `50000` | Maximum records read across all input files (`0` = unlimited). |
| `Sandbox:MaxResultBytes` | `67,108,864` (64 MB) | Maximum JSON result size accepted from `fbmcp-w`. |
| `Sandbox:MaxConcurrent` | `2` | Maximum concurrent sandbox processes across all users (waiting up to `QueueSeconds = 5`). |
| `Sandbox:RunsPerMinute` | `6` | Per-user sliding rate limit (`SandboxOutcome.RateLimited`). |

## Endpoints

Gated by the `sandbox` entitlement flag:

| Method | Path | Policy | Description |
| --- | --- | --- | --- |
| `GET` | `/api/v1/sandbox/status` | `Operator` | Reports whether the sandbox is enabled, its unavailability reason (if any), limits, and the installed `fbmcp-w` version. |
| `POST` | `/api/v1/sandbox/run` | `Operator` | Runs `fbmcp sandbox` against a workflow JSON config plus either pasted text or an uploaded file and returns the structured outcome and parsed preview result. |
