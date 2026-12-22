# Probe.NET Tasks

## Phase 0 — Technical Feasibility (Complete)

- [x] **T0.1 Inspect development environment**
  - Acceptance: Verified SDKs (`11.0.101`, `9.0.321`), runtimes/packs (`net8.0`–`net11.0`), local NuGet cache (Roslyn `5.0.0`, `Microsoft.Build.Locator` `1.7.8`, `xunit` `2.9.3`), and sandbox behavior (`DOTNET_CLI_TELEMETRY_OPTOUT=1`).
- [x] **T0.2 Author architectural and planning documents**
  - Acceptance: `ARCHITECTURE.md`, `ROADMAP.md`, `TASKS.md`, `DECISIONS.md`, and `PROJECT_STATE.md` created.
- [x] **T0.3 Scaffold solution and verify build/restore**
  - Acceptance: `Probe.sln`, `Directory.Build.props`, `.gitignore`, and all Phase 1 projects (`src/*`, `tests/*`, `samples/Probe.Sample.Api`) restore and build cleanly (0 warnings, 0 errors).
- [x] **T0.4 Validate Roslyn MSBuildWorkspace + Method rewriting + AsyncLocal correlation**
  - Acceptance: Executable unit/feasibility tests pass for solution loading (both `MSBuildWorkspace` and restricted-sandbox `AdhocWorkspace` fallback), syntax rewriting + compilation check, and `AsyncLocal` parent-child isolation under `Task.WhenAll`.

## Phase 1 — Working Vertical Slice (Complete)

- [x] **T1.1 Implement `Probe.Core` models, plan schema, validation, and checksums**
  - Acceptance: `InstrumentationPlan`, `ProbeManifest`, `ProbeEvent`, `SessionMetadata`, `GlobMatcher`, `ChecksumUtility`, `StalenessChecker`, `schemas/instrumentation-plan.schema.json`, and passing `Probe.Core.Tests` (13/13).
- [x] **T1.2 Implement `Probe.Runtime` scope, AsyncLocal correlation, and bounded JSONL writer**
  - Acceptance: `ProbeScope` (sync/async/exception/cancellation), disabled-probe fast path, dynamic enable/disable, bounded channel (`BoundedChannelFullMode.Wait` + non-blocking `TryWrite`) with exact dropped-event counting, graceful flush, fail-safe error handling, and passing `Probe.Runtime.Tests` (7/7).
- [x] **T1.3 Implement `Probe.Roslyn` inspector, plan matcher, and `MethodProbeRewriter`**
  - Acceptance: Solution/project inspection, symbol discovery, plan preview, method rewriting (sync, async `Task`/`Task<T>`/`ValueTask`/`ValueTask<T>`, expression-bodied, `#line` preservation, conditional `#if/#else/#endif` trivia preservation, duplicate prevention, unsupported construct reporting), in-memory compilation verification, and passing `Probe.Roslyn.Tests` (5/5).
- [x] **T1.4 Implement `Probe.Build` isolated workspace and MSBuild runner**
  - Acceptance: Disposable isolated workspace copying source + ancestor build props up to Git root, `Probe.Runtime.dll` injection, `MSBuildLocator` env-var sanitization, `dotnet build` execution with portable PDBs, stale detection, zero changes to original Git working tree.
- [x] **T1.5 Implement `Probe.Collector` session store and instrumented process runner**
  - Acceptance: Session lifecycle storage (`session.json`, `manifest.json`, `events*.jsonl`, `stats*.json`), `latest` resolution, process launch with environment config.
- [x] **T1.6 Implement `Probe.Analysis` call tree, interval-union exclusive time, and hotspot engine**
  - Acceptance: Accurate call tree, interval-union exclusive time (verified on parallel `Task.WhenAll`), percentiles, unexplained elapsed time, quality reporting (`droppedEvents`, `incompleteSpans`, `orphanSpans`), filtered query, and Markdown/JSON export.
- [x] **T1.7 Implement `Probe.Cli` deterministic `probe` CLI**
  - Acceptance: All Phase 1 commands (`inspect`, `symbols`, `plan validate`, `plan preview`, `instrument`, `build`, `run`, `sessions list`, `analyze`, `tree`, `hotspots`, `query`, `export`, `clean`), strict JSON stdout / diagnostic stderr, stable exit codes (`0`, `1`, `2`, `3`).
- [x] **T1.8 Build `samples/Probe.Sample.Api` and end-to-end `Probe.IntegrationTests`**
  - Acceptance: Sample app demonstrates sequential independent awaits, parallel awaits with unexplained parent delay, repeated service calls (cache misses), CPU/repeated LINQ enumeration, exceptions, and cancellation. Integration test verifies identical original vs. instrumented behavior, detects all bottlenecks, confirms zero source mutation, and passes cleanly.
- [x] **T1.9 Update documentation and `PROJECT_STATE.md`**
  - Acceptance: `docs/*`, `TASKS.md`, `ROADMAP.md`, `DECISIONS.md`, and `PROJECT_STATE.md` updated with verified results.

## Phase 2 — Dynamic Probe Control & Local Collector (Next)

- [ ] **T2.1 Implement user-scoped named pipe IPC protocol between `Probe.Collector` and `Probe.Runtime`**
- [ ] **T2.2 Add `probe collect start|stop|pause|resume|clear|mark` and multi-process session support**
- [ ] **T2.3 Add `probe probes list|enable|disable|reset` live runtime control commands**
- [ ] **T2.4 Add `probe compare --baseline <s1> --current <s2>` regression/improvement diffing**
