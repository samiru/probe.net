# AI Agent Investigation Workflow

Probe.NET supports iterative, progressive-disclosure performance investigations without overwhelming an LLM context window with raw traces — and without restarting the target application between probe-filtering passes.

## Workflow 1: Standalone Isolated Run (Batch / CLI)

```powershell
probe inspect samples/Probe.Sample.Api/Probe.Sample.Api.csproj --json
probe plan validate samples/Probe.Sample.Api/sample-plan.json --json
probe plan preview samples/Probe.Sample.Api/sample-plan.json --json
probe instrument samples/Probe.Sample.Api/sample-plan.json --json
probe build --json
probe run --scenario "Load customer dashboard" --json -- --run-scenario
probe analyze --session latest --top 10 --json
probe tree --session latest --depth 4 --json
probe query --session latest --method "*Discount*" --json
probe export --session latest --format markdown --output report.md
```

## Workflow 2: Live Collector & Zero-Restart Probe Refinement (Phase 2)

Compile a broad set of probes once into an isolated development build, then narrow or widen active telemetry dynamically while the application keeps running (including multi-process solutions):

```powershell
# 1. Start local user-scoped collector for the workspace
probe collect start --session live-dashboard --workspace <ws> --json

# 2. Launch instrumented process(es) pointing at the collector pipe
#    (or attach from Visual Studio with PROBE_COLLECTOR_PIPE set)
probe run --workspace <ws> --attach -- --run-scenario

# 3. Verify connected processes and compiled-in probes
probe collect processes --json
probe probes list --json

# 4. Mute noisy probes dynamically without restarting the app
probe probes disable --method "*GetCustomerDiscountAsync*" --json
probe collect clear --json
probe collect mark --name "Filtered run" --phase start --json

# 5. Pause/resume recording around specific UI actions
probe collect pause --json
probe collect resume --json

# 6. Stop recording, inspect chronological timeline, and compare against baseline
probe collect stop --shutdown --json
probe timeline --session latest --json
probe compare --baseline <session-1> --current <session-2> --json
```

## Progressive Disclosure Fields

- `hotspots[].durationMs`: inclusive wall-clock elapsed time
- `hotspots[].calls`: exposes repeated/N+1 service calls
- `hotspots[].unexplainedElapsedMs`: wall-clock time inside a method not covered by instrumented children (computed via child interval union)
- `hotspots[].parallelOverlapMs`: concurrent overlap across `Task.WhenAll` branches
- `hotspots[].availableProbeTypes`: indicates finer-grained probes (`await`, `invocation`, `loop`, `branch`) available inside that hotspot
- `quality`: explicit accounting for `droppedEvents`, `incompleteSpans`, `orphanSpans`, and `staleSourcesDetected`
