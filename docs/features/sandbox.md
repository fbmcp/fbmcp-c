# Sandbox

The portal's sandbox runs a workflow config on one log file or paste through the agent's real pipeline, and shows what it would extract, match and count, and why a line did not match. fbmcp-c stores nothing of it. The engine side is the agent's `sandbox` command.

## API (operator)

| Call | What |
|---|---|
| `GET /api/v1/sandbox/status` | Whether the sandbox can run (and why not), the agent version it runs, the versions the agents run, and the limits. |
| `POST /api/v1/sandbox/run` | Multipart form: `config`, and either `file` or `text`. `fileName` names a paste, `machineName` is the terminal for `terminal.source: machineName`. |

`run` answers:

| Status | When |
|---|---|
| 200, `status: ok` | The result: run, line verdicts, rows and rule rows, events. |
| 200, `status: invalid` | The config has errors; nothing ran. |
| 200, `status: timeout`, `memoryLimit`, `diskLimit` or `failed` | The run stopped; `message` says why. |
| 400 | The config is not a JSON object, or not exactly one of `file` and `text`. |
| 413 | The input is over `MaxUploadBytes`. |
| 429 | The user started `RunsPerMinute` runs in the last minute. |
| 503 | The sandbox is off, the agent binary is missing, all slots are busy, or the agent's licenses are unusable. |

## Settings (`Sandbox`)

| Key | Default | Meaning |
|---|---|---|
| `Enabled` | false | The sandbox is off until an admin turns it on. |
| `FbmcpWPath` | `fbmcp-w/fbmcp.exe` | The agent binary, relative to fbmcp-c's folder. |
| `InstanceConfig` | `fbmcp-w/fbmcp.json` | The instance config passed as `--config`. |
| `TempDir` | system temp + `fbmcp-c-sandbox` | Where run folders are made. |
| `MaxUploadBytes` | 5 MB | Upload and paste size. The request itself is capped at 8 MB. |
| `TimeoutSeconds` | 10 | The run is killed after this. |
| `MaxMemoryMb` | 1024 | The run is killed above this working set. |
| `MaxDiskMb` | 256 | The run is killed when its folder holds more than this. |
| `MaxDetail` | 5000 | Lines, rows and rule rows returned in detail. |
| `MaxRecords` | 50000 | Lines a run reads at most. 0: no limit. |
| `MaxResultBytes` | 64 MB | A larger result is dropped. |
| `MaxConcurrent`, `QueueSeconds` | 2, 5 | Runs at once; how long a run waits for a slot. |
| `RunsPerMinute` | 6 | Per user. |

## Safeguards

- **One process per run.** The agent gets the config on stdin and a private folder as an argument. A crash or kill ends one run, not the API. The process tree is killed on timeout, memory or a cancelled request.
- **A private folder per run**, deleted when the run ends. A sweep deletes folders a crash left behind at start.
- **The input file name** loses its folders and odd characters, so it cannot point outside the folder.
- **A short environment.** The child gets only PATH, temp, home, system, `DOTNET_*` and `FBMCP_*LICENSE*` variables.
- **The engine's own rules.** The user's reporters are replaced by files, parse plugins are refused, `${env:}` is not expanded, and run-folder paths are removed from the result.
- **Nothing stored.** The only row written is `sandbox.run` with the user, workflow id, input size, outcome and duration: never the input, its name or the config. Nothing is logged from the child's output.
- **Bounded disk and work.** The run folder is measured every 100 ms, and the engine reads at most `MaxRecords` lines.

## Shipping

fbmcp-c runs the agent release pinned in `.github/dependencies.env`; it must have the `sandbox` command. `scripts/fetch-fbmcp-w.sh <platform> <folder>` downloads it and checks its checksum.

- **Release packages** carry the agent binary and an instance config that reads fbmcp-c's own `licenses/` folder.
- **Docker** copies the binary from the agent image of the same build, with an instance config that reads `/licenses`.
