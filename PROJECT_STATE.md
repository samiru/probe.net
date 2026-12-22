# Probe.NET Project State

## Current Implementation Phase
- **Phase 0 (Technical Feasibility)**: Complete.
- **Phase 1 (Working Vertical Slice)**: Complete (`41a2df2`).
- **Phase 2 (Dynamic Probe Control & Local Collector)**: Complete (`efde2ee`).
- **Phase 3 (Fine-Grained Instrumentation)**: Complete (`28b4951`).
- **Phase 4 (Enterprise Application Support)**: Complete and verified end-to-end.
- **Next Phase**: Phase 5 — Advanced Diagnostics & Ecosystem (EventPipe correlation, `Probe.Benchmarks`, Razor `.g.cs` research, Hot Reload study, MCP server, Playwright hook).

## Current Architecture
- **Solution**: `Probe.sln` (`net10.0` toolkit & tests; `net8.0` zero-dependency `Probe.Runtime`), plus `samples/Probe.Sample.Enterprise.sln` (`Probe.Sample.Blazor` + `Probe.Sample.Api`).
- **Components**:
  - `src/Probe.Core`: Plan schema & validator, glob matching, manifest, checksums, telemetry, inspection, and IPC models.
  - `src/Probe.Runtime`: `ProbeScope` (with `ActivitySource("Probe.Runtime")` & W3C `Activity` propagation), `ProbeLoopScope`, `RecordBranchHit`/`RecordCounter`, `AsyncLocal<InvocationFrame?>`, bounded channel JSONL writer, `ProbeIpcClient` (`PipeOptions.CurrentUserOnly`, `hello_ack`).
  - `src/Probe.Roslyn`: `MsBuildWorkspaceLoader`, `MethodEligibilityAnalyzer`, `CompositeProbeRewriter` (`method`, `await`, `invocation`, `loop`, `branch`, `block`, `statement`, `counter`), `RoslynInstrumentationEngine`.
  - `src/Probe.Build`: `IsolatedWorkspaceBuilder`, `VisualStudioWorkflowPreparer` (Workflow B isolated `launchSettings.json`).
  - `src/Probe.Collector`: `SessionStore`, `InstrumentedProcessRunner`, `ProbeCollectorServer` (multi-process dual named pipes), `ProbeCollectorClient`.
  - `src/Probe.Analysis`: `IntervalUnionCalculator`, `SessionAnalyzer` (with cross-process W3C trace stitching), `BlazorDiagnosticsAnalyzer`, `TimelineAndComparisonEngine`, `MarkdownReportExporter`.
  - `src/Probe.Cli`: Deterministic `probe` CLI (`inspect`, `symbols`, `plan`, `instrument [--vs-profile]`, `prepare-vs`, `build`, `run`, `collect`, `probes`, `sessions`, `analyze`, `tree`, `hotspots`, `timeline`, `compare`, `query`, `export`, `clean`).

## Completed Functionality
- Multi-project enterprise Blazor + ASP.NET Core API workflow verified end-to-end:
  - True cross-process W3C `traceparent` propagation over live HTTP (`Probe.Sample.Blazor` -> `Probe.Sample.Api`) correlated into `DistributedTraces` across both OS processes.
  - Blazor code-behind diagnostics detecting `RepeatedParameterProcessing`, `DuplicateLifecycleDataLoading`, and `ExcessiveRenderRequests` with explicit browser-paint boundary notes.
  - Visual Studio F5 workflow (`--vs-profile` / `prepare-vs`) updating isolated `launchSettings.json` without touching the original repo.
  - OpenTelemetry compatibility verified via `ActivityListener` on `ActivitySource("Probe.Runtime")`.
- Automated test suites (**43/43 passed, 0 warnings, 0 errors**):
  - `Probe.Core.Tests`: 17/17 passed
  - `Probe.Runtime.Tests`: 9/9 passed
  - `Probe.Roslyn.Tests`: 11/11 passed
  - `Probe.IntegrationTests`: 6/6 passed

## Known Limitations
- Razor `.razor` generated `.g.cs` instrumentation (beyond `.razor.cs` code-behind files), EventPipe CPU/GC/allocation correlation, Hot Reload, Playwright browser-paint ingestion, MCP server, and `BenchmarkDotNet` overhead suite are scheduled for Phase 5.
- Safe opt-in `value` probes and SQLite session indexing remain scheduled for future iterations.

## Recommended Next Task
- **Phase 5**: Implement EventPipe diagnostics correlation (`CPU`, `GC`, `allocations`, `lock contention`), `tests/Probe.Benchmarks`, MCP server over `Probe` services, Playwright marker/paint integration, and Razor `.g.cs` / Hot Reload feasibility notes.

## Build and Test Commands
```powershell
dotnet restore Probe.sln
dotnet build Probe.sln
dotnet test Probe.sln
```
