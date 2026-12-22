# Probe.NET CLI Reference

The `probe` CLI provides deterministic, non-interactive execution for both AI agents and human developers.

## Output & Exit Code Contract

- Passing `--json` guarantees strictly valid JSON on `stdout`. All diagnostic warnings and logs go to `stderr`.
- Exit codes:
  - `0`: Success
  - `1`: General or target process runtime error
  - `2`: CLI usage or plan validation error
  - `3`: Roslyn verification or isolated `dotnet build` error

## Commands (Phase 1)

```powershell
# Discover solution structure and instrumentable methods
probe inspect MySolution.sln --json
probe symbols --project MyProject.csproj --json

# Validate and preview a declarative JSON plan (no files written)
probe plan validate plan.json --json
probe plan preview plan.json --json

# Create isolated instrumented workspace (original Git tree untouched)
probe instrument plan.json [--workspace <dir>] --json

# Build isolated workspace with portable PDBs
probe build [--workspace <dir>] [--session <name>] [--no-restore] --json

# Execute instrumented binary and record JSONL telemetry session
probe run [--workspace <dir>] [--project <name>] [--scenario "<label>"] --json -- --app-arg

# Inspect recorded sessions and analyze results
probe sessions list --json
probe analyze --session latest --top 20 --json
probe tree --session latest --depth 8 --json
probe hotspots --session latest --top 20 --json
probe query --session latest --method "*GetDiscount*" --json
probe export --session latest --format markdown [--output report.md]

# Dispose generated workspaces and/or sessions
probe clean [--workspace <dir>] [--session <name>] [--sessions] [--all] --json
```

## Environment Variables

- `PROBE_HOME`: Overrides root directory for workspaces and sessions (default: `%LOCALAPPDATA%\probe-net`, falling back to `%TEMP%\probe-net`).
- `PROBE_SESSION_ID`, `PROBE_OUTPUT_PATH`, `PROBE_STATS_PATH`, `PROBE_ENABLED`, `PROBE_BUFFER_CAPACITY`, `PROBE_DISABLED_PROBES`, `PROBE_ENABLED_PROBES`: Automatically configured by `probe run` for the target process.
