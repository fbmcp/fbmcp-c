# Sandbox

The portal's sandbox runs a workflow config on one log file or paste through fbmcp-w's real pipeline, and shows what
it would extract, match and count, and why a line did not match. fbmcp-c stores nothing of it. Code:
`src/Fbmcp.Api.Core/Sandbox/SandboxService.cs`, `src/Fbmcp.Api/Operator/SandboxEndpoints.cs`. The engine side is
fbmcp-w's `fbmcp sandbox` command (fbmcp-w `docs/features/sandbox.md`).

## API (operator)

| Call | What |
|---|---|
| `GET /api/v1/sandbox/status` | Whether the sandbox can run (and why not), the fbmcp-w version it runs, the versions the agents run, and the limits. |
| `POST /api/v1/sandbox/run` | Multipart form: `config` (the workflow JSON; comments and trailing commas are fine), and either `file` or `text`. `fileName` names a paste (default `paste.log`), `machineName` is the terminal for `terminal.source: machineName`. |

`run` answers:

| Status | When |
|---|---|
| 200, `status: ok` | The result: run, line verdicts, rows and rule rows, events (fbmcp-w's result, plus `durationMs` and `engineVersion`). |
| 200, `status: invalid` | The config has errors (`issues`); nothing ran. |
| 200, `status: timeout`, `memoryLimit`, `diskLimit` or `failed` | The run stopped; `message` says why. A result fbmcp-c cannot read (another fbmcp-w version) is `failed` too. |
| 400 | The config is not a JSON object, or not exactly one of `file` and `text`. |
| 413 | The input is over `MaxUploadBytes`. |
| 429 | The user started `RunsPerMinute` runs in the last minute. |
| 503 | The sandbox is off, fbmcp-w is missing, all slots are busy, or fbmcp-w's licenses are not usable. |

## Settings (`Sandbox` in appsettings.json)

| Key | Default | Meaning |
|---|---|---|
| `Enabled` | false | The sandbox is off until an admin turns it on. |
| `FbmcpWPath` | `fbmcp-w/fbmcp.exe` | fbmcp-w's `fbmcp`, relative to fbmcp-c's folder. On Linux and macOS, `fbmcp-w/fbmcp` is found too. The release packages and the Docker image carry it with its native libraries (see [Shipping](#shipping)). |
| `InstanceConfig` | `fbmcp-w/fbmcp.json` | The instance config passed as `--config` (licenses, native settings). |
| `TempDir` | system temp + `fbmcp-c-sandbox` | Where run folders are made. |
| `MaxUploadBytes` | 5 MB | Upload and paste size. The request itself is capped at 8 MB. |
| `TimeoutSeconds` | 10 | The run is killed after this. |
| `MaxMemoryMb` | 1024 | The run is killed when its working set passes this. |
| `MaxDiskMb` | 256 | The run is killed when its folder (input, rows, rule rows) holds more than this. |
| `MaxDetail` | 5000 | Lines, rows and rule rows returned in detail; the counts cover everything. |
| `MaxRecords` | 50000 | Lines a run reads at most, over all files of the input. fbmp stops there; `lines.limited` says so, and every count, row and flow is about those lines. 0: no limit. |
| `MaxResultBytes` | 64 MB | A larger result is dropped. |
| `MaxConcurrent`, `QueueSeconds` | 2, 5 | Runs at once; a run waits this long for a slot, then gets 503. |
| `RunsPerMinute` | 6 | Per user. |

## Safeguards

- **One process per run.** `fbmcp sandbox` gets the config on stdin and its private folder as an argument. A crash
  or a kill ends one run, not the API. The process tree is killed on timeout, memory, or a cancelled request.
- **A private folder per run** (`<TempDir>/<guid>`, mode 0700 on Unix), deleted when the run ends, whatever happens.
  `Sweep()` deletes folders a crash left behind when fbmcp-c starts.
- **The input file name** loses its folders and odd characters (`SafeName`), so it cannot point outside the folder.
- **A short environment.** The child gets only PATH, temp, home, system, `DOTNET_*` and `FBMCP_*LICENSE*` variables
  (`KeepVariable`): no connection strings or keys.
- **The engine's own rules** (fbmcp-w): the user's reporters are replaced by files in the run folder, parse plugins
  are refused, `${env:}` is not expanded, the folder extraction strategy runs in memory, and paths of the run folder
  are removed from the result.
- **Nothing stored.** The only row written is the action log entry `sandbox.run` with the user, the workflow id, the
  input size, the outcome and the duration: never the input, its name or the config. Nothing is logged from the
  child's output; a failure is logged by exit code only.
- **Bounded disk.** The run folder is measured with the memory, every 100 ms (`FolderBytes`). A small archive that
  expands into many matched rows is killed at `MaxDiskMb`.
- **Bounded work.** fbmp reads at most `MaxRecords` lines over the whole input (fbmp's explain-session record limit),
  so a small archive of many files still stops there.

Tests:

- `tests/Fbmcp.Api.IntegrationTests/SandboxTests.cs` runs the endpoints against a fake `fbmcp`
  (`tests/FakeFbmcpW`). It proves that no table but the action log changed, no file survives, no log line holds the
  input or its name, and the child sees none of the server's variables. It also covers the limits (timeout, result
  size, disk, concurrency, rate, upload size), which a real run cannot hit on purpose.
- `tests/Fbmcp.Api.IntegrationTests/RealSandboxTests.cs` runs the endpoints against the real fbmcp-w: a paste, an
  uploaded zip with a machine name, a config error, and the line limit. It finds fbmcp-w at `FBMCPC_TEST_FBMCPW`, else
  in a sibling checkout's package (`../fbmcp-w/artifacts/stage/fbmcp-w-*/fbmcp`, from fbmcp-w's `scripts/package.sh`),
  and its licenses in `FBMCP_W_LICENSE`, `FBME_LICENSE`, `FBMP_LICENSE` and `FBMDR_LICENSE`, else in a sibling
  fbmcp-l's issued CI licenses. Without fbmcp-w the tests pass without running, except when
  `FBMCPC_REQUIRE_FBMCPW=1` (CI), where they fail.
- `SandboxResultContractTests` checks fbmcp-c's reading of `tests/TestData/sandbox/result.json`, made by fbmcp-w's
  `SandboxTests.The_result_json_has_every_section` (`FBMCPW_SANDBOX_SAMPLE=<file>`); refresh it when fbmcp-w's result
  changes.

## Shipping

fbmcp-c runs the fbmcp-w release pinned in `.github/dependencies.env` (`FBMCP_W_REF`); it must have the `sandbox`
command. `scripts/fetch-fbmcp-w.sh <platform> <folder>` downloads it, checks its checksum, and unpacks `fbmcp` (or
`fbmcp.exe`) and its `runtimes/` into the folder.

- **Release packages** (`ci.yml`, package job): each `fbmcp-c-X.Y.Z-<platform>` holds `fbmcp-w/` with fbmcp-w for that
  platform and `fbmcp-w/fbmcp.json`, which reads fbmcp-w's licenses (`fbmcp-w.lic`, `fbme.lic`, `fbmp.lic`,
  `fbmdr.lic`) from fbmcp-c's own `licenses/` folder. Put them there and set `Sandbox:Enabled` to `true`.
- **Docker** (fbmcp-docker): the fbmcp-c image copies fbmcp-w from the fbmcp-w image of the same build into
  `/app/fbmcp-w`, with an instance config that reads `/licenses`. The compose file turns the sandbox on
  (`FBMCPC_SANDBOX`).
- **CI** (`ci.yml`): every test job downloads the pinned fbmcp-w and runs `RealSandboxTests` with
  `FBMCPC_REQUIRE_FBMCPW=1`. It needs the `FBMCP_W_LICENSE`, `FBME_LICENSE`, `FBMP_LICENSE` and `FBMDR_LICENSE`
  secrets in this repository.

Start-up cost (S0 of the plan), measured on an Apple M4 with fbmcp-w's NativeAOT build, 20 runs each (median):
`fbmcp version` 7 ms; a sandbox run of 2 lines 21 ms; of 5 MB (74,841 lines) 70 ms, using 100 MB of memory. A run
pays for loading the natives and licenses, but that is small next to the 10 s timeout, so no warm processes are kept.

## Known gaps

- fbme's extraction limits (`max_entries`, `max_total_output`, `max_ratio`) are not exposed through its C API, so the
  sandbox cannot lower them. A zip bomb is bounded by the memory cap, the disk cap and the timeout instead; nothing
  is extracted to disk.
