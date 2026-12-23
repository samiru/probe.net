# Model Context Protocol (MCP) Server

Probe.NET exposes a zero-dependency stdio JSON-RPC 2.0 MCP server (`probe mcp`) over the same deterministic application services as the CLI.

## Launching

```powershell
dotnet run --project src/Probe.Cli -- mcp
# or using the compiled binary:
probe mcp
```

## Example MCP Client Configuration

```json
{
  "mcpServers": {
    "probe-net": {
      "command": "dotnet",
      "args": ["C:/path/to/probe.net/src/Probe.Cli/bin/Debug/net10.0/probe.dll", "mcp"]
    }
  }
}
```

## Exposed Tools

| Tool | Description |
|---|---|
| `probe_inspect` | Inspect a `.sln`/`.csproj` and list instrumentable methods |
| `probe_plan_validate` | Validate a declarative JSON instrumentation plan |
| `probe_plan_preview` | Preview matched probes and skipped constructs |
| `probe_instrument` | Create an isolated instrumented workspace (`vsProfile`, `pipe`) |
| `probe_build` | Build isolated workspace with portable PDBs |
| `probe_run` | Run instrumented binary (`diagnostics`, `pipe`, `scenario`) |
| `probe_analyze` | Compact hotspot, Blazor, distributed, runtime diagnostics, and Playwright summary |
| `probe_tree` | Depth-bounded execution call tree |
| `probe_hotspots` | Ranked hotspot table |
| `probe_timeline` | Chronological timeline of spans and scenario markers |
| `probe_compare` | Baseline vs. current regression/improvement comparison |
| `probe_query` | Filtered invocation/symbol query |
| `probe_collect_control` | Live collector actions (`start`, `stop`, `pause`, `resume`, `clear`, `mark`, `status`, `processes`); passing `workspace` without `pipe` auto-resolves & validates `PROBE_COLLECTOR_PIPE`, warns on mismatches, and `status` reports exact pipe, source, and active session |
| `probe_probes_control` | Live probe toggling (`list`, `enable`, `disable`, `reset`) without restarting the app; accepts optional `workspace` to auto-resolve the collector pipe |
