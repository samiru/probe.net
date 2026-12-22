# Probe.NET Project State

## Current Implementation Phase
- **Phase 0 (Technical Feasibility)**: Complete.
- **Phase 1 (Working Vertical Slice)**: Complete and verified end-to-end.
- **Next Phase**: Phase 2 — Dynamic Probe Control & Local Collector IPC.

## Current Architecture
- **Solution**: `Probe.sln` (`net10.0` toolkit & tests; `net8.0` zero-dependency `Probe.Runtime`).
- **Components**:
  - `src/Probe.Core`: JSON plan schema (`schemas/instrumentation-plan.schema.json`), `PlanValidator`, `GlobMatcher`, `ProbeManifest`, `ChecksumUtility`, `StalenessChecker`, telemetry & inspection DTOs.
  - `src/Probe.Runtime`: `struct ProbeScope`, `AsyncLocal<InvocationFrame?>` correlation, bounded channel (`Wait` mode + non-blocking `TryWrite`) JSONL writer, dropped-event counter, dynamic probe override registry, fail-safe shutdown.
  - `src/Probe.Roslyn`: `MsBuildWorkspaceLoader` (`MSBuildWorkspace` primary + `AdhocWorkspace` fallback when named pipes are blocked), `MethodEligibilityAnalyzer`, `MethodProbeRewriter` (`#line` + `#if/#else/#endif` trivia preservation + expression-bodied conversion), `RoslynInstrumentationEngine` with in-memory compilation verification.
  - `src/Probe.Build`: `IsolatedWorkspaceBuilder` (copies source + ancestor build props up to `.git` root, injects `Probe.Runtime.dll`, sanitizes `MSBuildLocator` env vars before spawning `dotnet build`, preserves portable PDBs).
  - `src/Probe.Collector`: `SessionStore` and `InstrumentedProcessRunner`.
  - `src/Probe.Analysis`: `IntervalUnionCalculator`, `SessionAnalyzer`, `MarkdownReportExporter`.
  - `src/Probe.Cli`: Deterministic `probe` CLI (`inspect`, `symbols`, `plan validate|preview`, `instrument`, `build`, `run`, `sessions list`, `analyze`, `tree`, `hotspots`, `query`, `export`, `clean`).
  - `samples/Probe.Sample.Api`: Sample ASP.NET Core / `--run-scenario` app with deliberate bottlenecks and `sample-plan.json`.

## Completed Functionality
- Full end-to-end pipeline verified on `samples/Probe.Sample.Api`:
  - `inspect` -> `plan validate` -> `plan preview` -> `instrument` -> `build` -> `run` -> `sessions list` -> `analyze` -> `tree` -> `hotspots` -> `query` -> `export` -> `clean`.
- Verified original source tree remains byte-for-byte unchanged and original vs. instrumented outputs are identical.
- Verified detection of sequential awaits, parallel `Task.WhenAll` overlap (`~55ms`) + unexplained parent elapsed time (`~43ms`), repeated cache-miss calls (`4x`), CPU/LINQ work, exceptions (type only, no message leaked), and cancellations.
- Automated test suites:
  - `Probe.Core.Tests`: 13/13 passed
  - `Probe.Runtime.Tests`: 7/7 passed
  - `Probe.Roslyn.Tests`: 5/5 passed
  - `Probe.IntegrationTests`: 1/1 passed (full end-to-end CLI pipeline)

## Known Limitations
- Phase 1 implements method-level probes only; fine-grained probes (`await`, `invocation`, `block`, `statement`, `loop`, `branch`, `counter`, `value`) are scheduled for Phase 3.
- Non-async `Task`/`ValueTask` pass-through methods and unsupported language constructs (`yield`, `IAsyncEnumerable`, `ref` returns, `ref struct`, `unsafe`, `async void`, `goto`, compiler-generated, bodyless declarations) are explicitly skipped and reported.
- Local named-pipe IPC collector and live `probe probes enable/disable` CLI commands are scheduled for Phase 2.
- `Probe.Benchmarks` and `samples/Probe.Sample.Blazor` are scheduled for later phases.

## Outstanding Technical Problems
- None blocking Phase 1. Note that in locked-down sandboxes where `AppData\Roaming\NuGet\NuGet.Config` and Windows Named Pipes are denied, NuGet restore requires normal host permissions while builds/unit tests run cleanly inside the sandbox (`--no-restore --disable-build-servers -m:1 -p:UseSharedCompilation=false`).

## Recommended Next Task
- **T2.1**: Implement user-scoped named pipe IPC protocol between `Probe.Collector` and `Probe.Runtime` for live recording control (`probe collect start|stop`) and dynamic runtime probe toggling (`probe probes list|enable|disable|reset`).

## Build and Test Commands
```powershell
dotnet restore Probe.sln
dotnet build Probe.sln
dotnet test Probe.sln
```
(In restricted sandboxes after restore: set `$env:DOTNET_CLI_TELEMETRY_OPTOUT='1'` and pass `--no-restore --disable-build-servers -m:1 -p:UseSharedCompilation=false` for build/unit tests.)
