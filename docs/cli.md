# Probe.NET CLI Reference

The `probe` CLI provides deterministic, non-interactive execution for both AI agents and human developers.

## Output & Exit Code Contract

- Passing `--json` guarantees strictly valid JSON on `stdout`. All diagnostic warnings and logs go to `stderr`.
- Exit codes:
  - `0`: Success
  - `1`: General or target process runtime error
  - `2`: CLI usage or plan validation error
  - `3`: Roslyn verification or isolated `dotnet build` error

## Inspection, Planning, Instrumentation & Execution

```powershell
# Discover solution structure and instrumentable methods
probe inspect MySolution.sln --json
probe symbols --project MyProject.csproj --json

# Validate and preview a declarative JSON plan (no files written)
probe plan validate plan.json --json
probe plan preview plan.json --json

# Create isolated instrumented workspace (original Git tree untouched)
# Pass --vs-profile to also generate Visual Studio F5 launch profiles in the isolated workspace
probe instrument plan.json [--workspace <dir>] [--vs-profile] [--pipe <prefix>] --json
probe prepare-vs [--workspace <dir>] [--session <id>] [--pipe <prefix>] --json

# Build isolated workspace with portable PDBs
probe build [--workspace <dir>] [--session <name>] [--no-restore] --json

# Execute instrumented binary standalone (JSONL) or attached to a live collector (--pipe / --attach)
probe run [--workspace <dir>] [--project <name>] [--scenario "<label>"] [--pipe <prefix>|--attach] --json -- --app-arg
```

## Live Collector & Dynamic Runtime Probe Control (Phase 2)

> **Workspace pipe auto-resolution & mismatch validation:** Whenever `--workspace <dir>` is passed without `--pipe`, `probe collect`, `probe probes`, and `probe run --attach` inspect the workspace's isolated `Properties/launchSettings.json` (`PROBE_COLLECTOR_PIPE`) and `workspace-state.json` to automatically select the matching pipe prefix. If `--pipe` disagrees with the workspace's launch profile (or multiple launch profiles conflict), Probe.NET emits a prominent `WARN:` on `stderr` and populates `status.pipeMismatch`, `status.workspaceConfiguredRuntimePipe`, and `warnings` in JSON output. `probe collect status` always reports the exact `pipePrefix`, `controlPipe`, `runtimePipe`, `pipeSource`, `activeSessionId`, and `workspacePath` (including when offline).

```powershell
# Start or control the local user-scoped named-pipe collector
probe collect serve [--workspace <dir>] [--pipe <prefix>] [--manifest <path>] [--session <name>]
probe collect start [--session <name>] [--scenario "<label>"] [--workspace <dir>] [--manifest <path>] [--pipe <prefix>] --json
probe collect status [--workspace <dir>] [--pipe <prefix>] --json
probe collect processes [--workspace <dir>] [--pipe <prefix>] --json
probe collect pause [--workspace <dir>] [--pipe <prefix>] --json
probe collect resume [--workspace <dir>] [--pipe <prefix>] --json
probe collect clear [--workspace <dir>] [--pipe <prefix>] --json
probe collect mark --name "Open event history" [--phase point|start|end] [--details "<text>"] [--workspace <dir>] [--pipe <prefix>] --json
probe collect stop [--workspace <dir>] [--pipe <prefix>] [--shutdown] --json

# Dynamically inspect and toggle compiled-in probes without restarting the app
probe probes list [--id <pat>] [--method <pat>] [--namespace <pat>] [--type <pat>] [--workspace <dir>] [--pipe <prefix>] --json
probe probes enable --id p-0001 [--workspace <dir>] [--pipe <prefix>] --json
probe probes disable --method "*GetDiscount*" [--workspace <dir>] [--pipe <prefix>] --json
probe probes enable --namespace "MyApp.Services.*" [--workspace <dir>] [--pipe <prefix>] --json
probe probes reset [--workspace <dir>] [--pipe <prefix>] --json
```

## Session Analysis, Timeline, Comparison & Cleanup

```powershell
probe sessions list --json
probe analyze --session latest --top 20 --json
probe tree --session latest --depth 8 --json
probe hotspots --session latest --top 20 --json
probe timeline --session latest --limit 200 --json
probe compare --baseline <session-1> --current <session-2> --json
probe query --session latest --method "*GetDiscount*" --json
probe export --session latest --format markdown [--output report.md]
# Bare `probe clean` previews owned workspaces/sessions without deleting anything.
# Explicit targets require verified Probe.NET ownership markers; bulk cleanup skips unowned siblings.
probe clean [--workspace <dir>] [--session <id>] [--all-workspaces] [--sessions] [--all] --json
```

## Environment Variables

- `PROBE_HOME`: Overrides root directory for workspaces and sessions (default: `%LOCALAPPDATA%\probe-net`, falling back to `%TEMP%\probe-net`).
- `PROBE_PIPE_NAME`: Overrides the default user-scoped named-pipe prefix (`probe-net-<userHash>`).
- `PROBE_COLLECTOR_PIPE`: Runtime pipe name (`<prefix>-runtime`) for live IPC streaming and remote probe control.
- `PROBE_MANIFEST_PATH`: Path to `probe-manifest.json` announced by the process in its `hello` handshake.
- `PROBE_SESSION_ID`, `PROBE_OUTPUT_PATH`, `PROBE_STATS_PATH`, `PROBE_ENABLED`, `PROBE_BUFFER_CAPACITY`, `PROBE_DISABLED_PROBES`, `PROBE_ENABLED_PROBES`: Standalone or initial runtime settings.
