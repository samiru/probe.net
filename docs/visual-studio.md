# Visual Studio F5 Debugging Workflow (Workflow B)

Probe.NET lets a developer debug an instrumented solution in Visual Studio (with full breakpoints and `#line`-mapped source stepping) while an AI agent collects and controls telemetry live over local named pipes — without ever modifying the original repository.

## Step-by-Step Workflow

### 1. Instrument and Generate Isolated Launch Profiles

```powershell
probe instrument samples/enterprise-plan.json --vs-profile --pipe my-session --json
```

Or prepare an existing instrumented workspace:

```powershell
probe prepare-vs --workspace <isolated-workspace> --pipe my-session --json
```

This injects a `"Probe.NET (Instrumented)"` launch profile into each executable project's isolated `Properties/launchSettings.json` with:
- `PROBE_ENABLED=1`
- `PROBE_COLLECTOR_PIPE=my-session-runtime`
- `PROBE_MANIFEST_PATH=<workspace>/probe-manifest.json`
- `PROBE_ACTIVITY_PROPAGATION=1`

Your original repository's `Properties/launchSettings.json` and source files remain completely untouched.

### 2. Start the Local Collector

```powershell
# Passing --workspace automatically resolves the pipe configured in the workspace's launchSettings.json / workspace-state.json.
# Passing a conflicting --pipe emits an explicit pipe-mismatch warning.
probe collect start --session my-session --workspace <isolated-workspace> --json
```

### 3. Debug in Visual Studio (F5)

1. Open `<isolated-workspace>\src\<YourSolution>.sln` in Visual Studio.
2. Select the **`Probe.NET (Instrumented)`** launch profile for your startup project(s) (or configure Multiple Startup Projects for Blazor + API).
3. Press **F5**.

Because `CompositeProbeRewriter` emits `#line hidden` on generated probe scaffolding and `#line <originalLine> "<originalFile>"` on user code, breakpoints and stack traces map cleanly to original source lines.

### 4. Inspect, Filter, and Iterate Live

```powershell
# Verify Visual Studio process(es) connected
probe collect processes --pipe my-session --json

# Mark scenario boundary before clicking a UI action
probe collect mark --name "Open Event History" --phase start --pipe my-session --json

# Toggle probes live without restarting F5 debugging
probe probes disable --method "*NoisyHelper*" --pipe my-session --json
probe collect clear --pipe my-session --json

# Analyze hotspots, distributed traces, and Blazor diagnostics
probe analyze --session latest --json
probe tree --session latest --depth 8

# Stop collector and dispose the isolated workspace when finished
probe collect stop --shutdown --pipe my-session --json
probe clean --workspace <isolated-workspace>
```
