# Probe.NET Tasks

## Phase 0 — Technical Feasibility (Complete)

- [x] **T0.1–T0.4**: Environment inspection, design docs, solution scaffolding, Roslyn/MSBuild/AsyncLocal feasibility.

## Phase 1 — Working Vertical Slice (Complete — commit `41a2df2`)

- [x] **T1.1–T1.9**: `Probe.Core`, `Probe.Runtime`, `Probe.Roslyn`, `Probe.Build`, `Probe.Collector`, `Probe.Analysis`, `Probe.Cli`, `Probe.Sample.Api`, end-to-end integration tests, `README.md`.

## Phase 2 — Dynamic Probe Control & Local Collector (Complete — commit `efde2ee`)

- [x] **T2.1–T2.7**: User-scoped dual named-pipe IPC (`PipeOptions.CurrentUserOnly`), `hello_ack` atomic startup sync, multi-process collector server/client, `probe collect`, `probe probes`, `probe timeline`, `probe compare`, disabled-probe overhead measurement.

## Phase 3 — Fine-Grained Instrumentation (Complete — commit `28b4951`)

- [x] **T3.1–T3.6**: `await`, `invocation`, `loop` (`ProbeLoopScope`), `branch`, `block` (`AnalyzeDataFlow` scope validation), `statement`, and `counter` probes.

## Phase 4 — Enterprise Application Support (Complete)

- [x] **T4.1 Multi-project solution instrumentation (`samples/Probe.Sample.Enterprise.sln`)**
  - Acceptance: Inspects, instruments, builds, and collects across multi-project `.sln` (`Probe.Sample.Blazor` + `Probe.Sample.Api`) without modifying original source files.
- [x] **T4.2 Blazor Server code-behind lifecycle instrumentation & diagnostics (`samples/Probe.Sample.Blazor`)**
  - Acceptance: Instruments `EventHistory.razor.cs` (`OnInitializedAsync`, `OnParametersSetAsync`, `OnAfterRenderAsync`, `RefreshBatchAsync` / `StateHasChanged` calls); `BlazorDiagnosticsAnalyzer` detects `RepeatedParameterProcessing`, `DuplicateLifecycleDataLoading`, `ExcessiveRenderRequests` and notes browser-paint boundary.
- [x] **T4.3 Distributed tracing via `Activity` / `ActivitySource` / W3C Trace Context / OpenTelemetry**
  - Acceptance: `ProbeRuntime.ActivitySource` integrates with OpenTelemetry listeners; `ProbeScope` propagates standard W3C `traceparent` over `HttpClient` to ASP.NET Core; `SessionAnalyzer` stitches cross-process spans and reports `DistributedTraces`.
- [x] **T4.4 Visual Studio F5 debugging workflow (Workflow B)**
  - Acceptance: `probe instrument --vs-profile` / `probe prepare-vs` patches isolated `Properties/launchSettings.json` with `"Probe.NET (Instrumented)"` profile without touching original repo; documented in `docs/visual-studio.md`.

## Phase 5 — Advanced Diagnostics & Ecosystem (Next)

- [ ] **T5.1 EventPipe correlation (CPU sampling, GC, allocation sampling, lock contention, thread pool)**
- [ ] **T5.2 Performance benchmark suite (`tests/Probe.Benchmarks`) with published measured overhead**
- [ ] **T5.3 Razor-generated `.g.cs` instrumentation research & Hot Reload feasibility**
- [ ] **T5.4 MCP server interface over Probe application services**
- [ ] **T5.5 Playwright browser-paint correlation hook**
