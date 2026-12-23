# Probe.NET Project State

## Current Implementation Phase
- **Phase 0 (Technical Feasibility)**: Complete.
- **Phase 1 (Working Vertical Slice)**: Complete (`41a2df2`).
- **Phase 2 (Dynamic Probe Control & Local Collector)**: Complete (`efde2ee`).
- **Phase 3 (Fine-Grained Instrumentation)**: Complete (`28b4951`).
- **Phase 4 (Enterprise Application Support)**: Complete (`75f92c9`).
- **Phase 5 (Advanced Diagnostics & Ecosystem)**: Complete (`9e5deb2`).
- **Phase 6 (Correctness & Safe Workspace Handling)**: Complete and verified in Release mode (`dotnet build Probe.sln -c Release` + `dotnet test Probe.sln -c Release --no-build`).

## Current Architecture
- **Solution**: `Probe.sln` (14 projects: 7 `src/*`, 5 `tests/*` including `Probe.Benchmarks`, 2 `samples/*` + `samples/Probe.Sample.Enterprise.sln`).
- **Components**:
  - `src/Probe.Core`: Plan schema & validator, glob matching, manifest, checksums, telemetry, IPC, runtime diagnostics, and Playwright models.
  - `src/Probe.Runtime` (`net8.0`, zero external dependencies): `ProbeScope` (W3C `Activity` / `ActivitySource("Probe.Runtime")`, `RecordBranchHit`, `RecordCounter`, `RecordValue`), `ProbeLoopScope`, `AsyncLocal<InvocationFrame?>`, bounded channel JSONL writer, `ProbeIpcClient` (`PipeOptions.CurrentUserOnly`, `hello_ack`), `ProbeDiagnosticsListener` (`System.Runtime` EventCounters + GC/ThreadPool snapshots).
  - `src/Probe.Roslyn`: `MsBuildWorkspaceLoader`, `MethodEligibilityAnalyzer`, `CompositeProbeRewriter` (all 9 probe kinds: `method`, `await`, `invocation`, `loop`, `branch`, `block`, `statement`, `counter`, safe `value`), `RoslynInstrumentationEngine`.
  - `src/Probe.Build`: `IsolatedWorkspaceBuilder`, `VisualStudioWorkflowPreparer` (Workflow B isolated `launchSettings.json`), `WorkspacePipeInspector` (automatic workspace `PROBE_COLLECTOR_PIPE` resolution & mismatch validation).
  - `src/Probe.Collector`: `SessionStore` (including `diagnostics-*.jsonl` and `playwright.json`), `InstrumentedProcessRunner`, `ProbeCollectorServer`, `ProbeCollectorClient`.
  - `src/Probe.Analysis`: `IntervalUnionCalculator`, `SessionAnalyzer` (cross-process W3C stitching, runtime diagnostics summary, Playwright browser-to-server correlation), `BlazorDiagnosticsAnalyzer`, `TimelineAndComparisonEngine`, `MarkdownReportExporter`.
  - `src/Probe.Cli`: Deterministic `probe` CLI + `ProbeMcpServer` (`probe mcp` stdio JSON-RPC 2.0 server exposing 14 tools).

## Completed Functionality & Measured Results
- All 5 planned implementation phases delivered and verified with **0 warnings, 0 errors**.
- **Release-mode measured overhead** (`tests/Probe.Benchmarks`, `.NET 10.0.16`, `win-x64`, 16 logical CPUs):
  - Original uninstrumented: `1.3 ns/call`, `0.0 B/call`
  - Globally disabled probe: `15.2 ns/call`, `0.0 B/call`
  - Selectively disabled probe: `36.9 ns/call`, `0.0 B/call`
  - Enabled probe (JSONL, no Activity): `1,036.9 ns/call`, `673.2 B/call`, `0 dropped`
  - Enabled probe (JSONL + W3C Activity): `1,545.3 ns/call`, `1,089.3 B/call`, `0 dropped`
  - Concurrent async (64 workers x 1k = 64k spans): `70.36 ms` total (`1,099.3 ns/span`), `0 dropped`
- Automated test suites (**87/87 passed, 0 failed, 0 skipped**):
  - `Probe.Core.Tests`: 47/47 passed
  - `Probe.Runtime.Tests`: 9/9 passed
  - `Probe.Roslyn.Tests`: 16/16 passed
  - `Probe.IntegrationTests`: 15/15 passed

## Known Limitations
- Blazor instrumentation targets `.razor.cs` code-behind files; inline `@code` blocks in `.razor` files and optional SQLite session indexing are documented as future enhancements (`docs/razor-and-hot-reload.md`, `docs/limitations.md`).
- Complex embedded awaits (`if (await ...)`), `out var` invocations, and escaping-variable block slices are intentionally skipped and reported to guarantee semantics preservation.

## Build, Test, and Benchmark Commands
```powershell
dotnet restore Probe.sln
dotnet build Probe.sln
dotnet test Probe.sln
dotnet run -c Release --project tests/Probe.Benchmarks
```
