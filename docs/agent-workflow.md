# AI Agent Investigation Workflow

Probe.NET supports iterative, progressive-disclosure performance investigations without overwhelming an LLM context window with raw traces.

## Example Iterative Investigation

### Step 1: Discover Targets
```powershell
probe inspect samples/Probe.Sample.Api/Probe.Sample.Api.csproj --json
```
Identify high-level entrypoints and application services (`OrderDashboardService`, `CatalogClient`, `PricingService`).

### Step 2: Author & Preview Plan
Create `plan.json` selecting service namespaces/types with `"probes": ["method"]`, then validate and preview:
```powershell
probe plan validate plan.json --json
probe plan preview plan.json --json
```
Inspect `matchedProbes` and `skippedTargets` before building.

### Step 3: Instrument, Build, and Run in Isolation
```powershell
probe instrument plan.json --json
probe build --json
probe run --scenario "Load customer dashboard" --json -- --run-scenario
```
Original source files remain completely unchanged.

### Step 4: Compact Summary & Progressive Disclosure
```powershell
probe analyze --session latest --top 10 --json
```
Examine:
- `hotspots[].durationMs`: inclusive wall-clock time
- `hotspots[].calls`: detect N+1 / duplicate calls (e.g. `GetCustomerDiscountAsync` called 4x)
- `hotspots[].unexplainedElapsedMs`: wall-clock time inside a method NOT explained by instrumented children (computed via child interval union)
- `hotspots[].parallelOverlapMs`: concurrent overlap across `Task.WhenAll` children
- `hotspots[].availableProbeTypes`: tells the agent which finer-grained probes (`await`, `invocation`, `loop`, `branch`) exist inside that hotspot for the next iteration
- `quality`: verify `droppedEvents == 0`, `incompleteSpans == 0`, `orphanSpans == 0`

### Step 5: Drill Down with Bounded Tree & Filtered Query
```powershell
probe tree --session latest --depth 4 --json
probe query --session latest --method "*Discount*" --json
probe export --session latest --format markdown --output report.md
```

### Step 6: Clean Up
```powershell
probe clean --all --json
```
