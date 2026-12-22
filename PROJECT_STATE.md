# Probe.NET Project State

## Current Implementation Phase
- **Phase 0 (Technical Feasibility)**: Complete.
- **Phase 1 (Working Vertical Slice)**: Complete (committed at `41a2df2`).
- **Phase 2 (Dynamic Probe Control & Local Collector)**: Complete and verified end-to-end.
- **Next Phase**: Phase 3 — Fine-Grained Instrumentation (`await`, `invocation`, `block`, `statement`, `loop`, `branch`, `counter`).

## Current Architecture
- **Solution**: `Probe.sln` (`net10.0` toolkit & tests; `net8.0` zero-dependency `Probe.Runtime`).
- **Components**:
  - `src/Probe.Core`: JSON plan schema (`schemas/instrumentation-plan.schema.json`), `PlanValidator`, `GlobMatcher`, `ProbeManifest`, `ChecksumUtility`, `StalenessChecker`, telemetry, inspection, and IPC/collector models.
  - `src/Probe.Runtime`: `struct ProbeScope`, `AsyncLocal<InvocationFrame?>` correlation, bounded channel (`Wait` mode + non-blocking `TryWrite`) JSONL writer, `ProbeIpcClient` (user-scoped named pipe with `hello`/`hello_ack` sync and fail-safe reconnection), dynamic probe override registry, fail-safe shutdown.
  - `src/Probe.Roslyn`: `MsBuildWorkspaceLoader` (`MSBuildWorkspace` primary + `AdhocWorkspace` fallback), `MethodEligibilityAnalyzer`, `MethodProbeRewriter`, `RoslynInstrumentationEngine` with in-memory compilation verification.
  - `src/Probe.Build`: `IsolatedWorkspaceBuilder` (copies source + ancestor build props up to `.git` root, injects `Probe.Runtime.dll`, sanitizes `MSBuildLocator` env vars, builds portable PDBs).
  - `src/Probe.Collector`: `SessionStore`, `InstrumentedProcessRunner`, `ProbeCollectorServer` (user-scoped dual named pipes, multi-process sessions, live probe filtering, scenario markers), `ProbeCollectorClient`.
  - `src/Probe.Analysis`: `IntervalUnionCalculator`, `SessionAnalyzer`, `TimelineAndComparisonEngine`, `MarkdownReportExporter`.
  - `src/Probe.Cli`: Deterministic `probe` CLI supporting Phase 1 + Phase 2 commands (`collect`, `probes`, `timeline`, `compare`, `run --pipe|--attach`).

## Completed Functionality
- Phase 1 vertical slice + Phase 2 live collector and dynamic runtime probe control:
  - Live `probe probes disable/enable/reset` (by `--id`, `--method`, `--type`, `--namespace`, `--project`) without restarting target processes.
  - Live `probe collect start|stop|pause|resume|clear|mark|status|processes` over user-scoped named pipes (`PipeOptions.CurrentUserOnly`).
  - Multi-process session collection (verified with two simultaneous instrumented `Probe.Sample.Api` OS processes).
  - Chronological `probe timeline` (interleaving spans + scenario markers) and `probe compare --baseline --current` regression/improvement classification.
  - Measured disabled-probe overhead: **25.7 ns/call** (globally disabled) and **55.0 ns/call** (selectively disabled), **0 bytes allocated** (Debug build).
- Automated test suites (**32/32 passed, 0 warnings, 0 errors**):
  - `Probe.Core.Tests`: 15/15 passed
  - `Probe.Runtime.Tests`: 8/8 passed
  - `Probe.Roslyn.Tests`: 5/5 passed
  - `Probe.IntegrationTests`: 4/4 passed

## Known Limitations
- Method-level probes only; fine-grained probes (`await`, `invocation`, `block`, `statement`, `loop`, `branch`, `counter`, `value`) are scheduled for Phase 3.
- Non-async `Task`/`ValueTask` pass-throughs and unsupported constructs (`yield`, `IAsyncEnumerable`, `ref` returns, `ref struct`, `unsafe`, `async void`, `goto`, compiler-generated, bodyless declarations) are explicitly skipped and reported.
- SQLite indexing for very large sessions, Blazor code-behind/Razor, OpenTelemetry distributed propagation, and EventPipe correlation are scheduled for Phases 4–5.

## Outstanding Technical Problems
- None blocking. In restricted sandboxes where named pipes and `AppData\Roaming\NuGet\NuGet.Config` are denied, unit tests run cleanly inside the sandbox (`--no-restore --disable-build-servers -m:1 -p:UseSharedCompilation=false`), while integration tests requiring NuGet restore and Windows Named Pipes run with normal host permissions.

## Recommended Next Task
- **T3.1**: Implement `await` probe rewriting in `Probe.Roslyn` (preserving `ConfigureAwait`, cancellation, exceptions, evaluation order, synchronization context, and `ValueTask` single-consumption rules).

## Build and Test Commands
```powershell
dotnet restore Probe.sln
dotnet build Probe.sln
dotnet test Probe.sln
```
