# Probe.NET Project State

## Current Implementation Phase
- **Phase 0 (Technical Feasibility)**: Complete.
- **Phase 1 (Working Vertical Slice)**: Complete (commit `41a2df2`).
- **Phase 2 (Dynamic Probe Control & Local Collector)**: Complete (commit `efde2ee`).
- **Phase 3 (Fine-Grained Instrumentation)**: Complete and verified end-to-end.
- **Next Phase**: Phase 4 — Enterprise Application Support (multi-project solutions, ASP.NET Core / Blazor code-behind, distributed tracing / OpenTelemetry, Visual Studio F5 workflow).

## Current Architecture
- **Solution**: `Probe.sln` (`net10.0` toolkit & tests; `net8.0` zero-dependency `Probe.Runtime`).
- **Components**:
  - `src/Probe.Core`: Plan schema & validator, glob matching, manifest, checksums, telemetry & IPC models.
  - `src/Probe.Runtime`: `ProbeScope`, `ProbeLoopScope` (single aggregated event per loop), `RecordBranchHit`/`RecordCounter`, `AsyncLocal<InvocationFrame?>` correlation, bounded channel JSONL writer, `ProbeIpcClient` (`PipeOptions.CurrentUserOnly`, `hello_ack` sync).
  - `src/Probe.Roslyn`: `MsBuildWorkspaceLoader`, `MethodEligibilityAnalyzer`, `CompositeProbeRewriter` (`method`, `await`, `invocation`, `loop`, `branch`, `block`, `statement`, `counter` with `AnalyzeDataFlow` scope validation), `RoslynInstrumentationEngine` with in-memory compilation verification.
  - `src/Probe.Build`: `IsolatedWorkspaceBuilder` (disposable workspace, ancestor build props up to `.git` root, `Probe.Runtime.dll` injection, `MSBuildLocator` env-var sanitization, portable PDB build).
  - `src/Probe.Collector`: `SessionStore`, `InstrumentedProcessRunner`, `ProbeCollectorServer` (dual user-scoped named pipes, multi-process sessions), `ProbeCollectorClient`.
  - `src/Probe.Analysis`: `IntervalUnionCalculator`, `SessionAnalyzer` (with `ProbeKind` and loop metrics), `TimelineAndComparisonEngine`, `MarkdownReportExporter`.
  - `src/Probe.Cli`: Deterministic `probe` CLI (`inspect`, `symbols`, `plan`, `instrument`, `build`, `run`, `collect`, `probes`, `sessions`, `analyze`, `tree`, `hotspots`, `timeline`, `compare`, `query`, `export`, `clean`).

## Completed Functionality
- Full method + fine-grained instrumentation (`method`, `await`, `invocation`, `loop`, `branch`, `block`, `statement`, `counter`) verified on `samples/Probe.Sample.Api`:
  - Drill-down `await` probes explain `OrderDashboardService.LoadEnrichedMetricsParallelAsync`'s previously unexplained `Task.Delay(35)` delay (`unexplainedElapsedMs` drops from ~43 ms to < 5 ms).
  - `PricingService.ComputeOrderAnalytics` loop probe aggregates all 40 iterations into 1 loop event (`TotalIterations == 40`) while inner invocation probes capture per-call LINQ hotspots.
  - Live named-pipe collector + zero-restart dynamic probe toggling + multi-process collection + `timeline` + `compare`.
- Automated test suites (**39/39 passed, 0 warnings, 0 errors**):
  - `Probe.Core.Tests`: 15/15 passed
  - `Probe.Runtime.Tests`: 8/8 passed
  - `Probe.Roslyn.Tests`: 11/11 passed
  - `Probe.IntegrationTests`: 5/5 passed

## Known Limitations
- Complex embedded awaits (e.g., `if (await ...)`), `out var`/pattern-declaring invocations, and block slices with escaping locals or shortened `using var` lifetimes are intentionally skipped and reported rather than rewritten unsafely.
- Safe opt-in `value` probes are scheduled for a later phase.
- Multi-project Blazor code-behind sample (`samples/Probe.Sample.Blazor`), W3C/OpenTelemetry distributed tracing, Visual Studio F5 workflow docs/tests, EventPipe correlation, and Razor `.razor` generated code instrumentation are scheduled for Phases 4–5.

## Recommended Next Task
- **T4.1–T4.4**: Phase 4 enterprise application support (multi-project solution instrumentation, `samples/Probe.Sample.Blazor` code-behind lifecycle instrumentation, `Activity` / W3C / OpenTelemetry correlation, and Visual Studio isolated solution workflow).

## Build and Test Commands
```powershell
dotnet restore Probe.sln
dotnet build Probe.sln
dotnet test Probe.sln
```
