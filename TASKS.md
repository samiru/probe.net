# Probe.NET Tasks

## Phase 0 — Technical Feasibility (Complete)

- [x] **T0.1–T0.4**: Environment inspection, design docs, solution scaffolding, Roslyn/MSBuild/AsyncLocal feasibility.

## Phase 1 — Working Vertical Slice (Complete — commit `41a2df2`)

- [x] **T1.1–T1.9**: `Probe.Core`, `Probe.Runtime`, `Probe.Roslyn`, `Probe.Build`, `Probe.Collector`, `Probe.Analysis`, `Probe.Cli`, `Probe.Sample.Api`, end-to-end integration tests, `README.md`.

## Phase 2 — Dynamic Probe Control & Local Collector (Complete — commit `efde2ee`)

- [x] **T2.1–T2.7**: User-scoped dual named-pipe IPC (`PipeOptions.CurrentUserOnly`), `hello_ack` atomic startup sync, multi-process collector server/client, `probe collect`, `probe probes`, `probe timeline`, `probe compare`, disabled-probe overhead measurement (`25.7 ns/call` global off, `55.0 ns/call` selective off, `0 B` allocated).

## Phase 3 — Fine-Grained Instrumentation (Complete)

- [x] **T3.1 Implement `await` probes**
  - Acceptance: Preserves `ConfigureAwait`, cancellation, exceptions, evaluation order, synchronization context, and `ValueTask` single-consumption; skips complex embedded awaits (`ComplexAwaitContext`).
- [x] **T3.2 Implement `invocation` probes**
  - Acceptance: Zero closure/delegate allocations; skips `out var`/pattern-declaring statements (`DeclaresOutOrPatternVariable`).
- [x] **T3.3 Implement `block` and `statement` probes**
  - Acceptance: Roslyn `AnalyzeDataFlow` scope/lifetime validation (`BlockVariableEscapesScope`, `BlockUsingLifetime`); explicit statement selection only.
- [x] **T3.4 Implement `loop` probes (`for`, `foreach`, `while`, `do-while`)**
  - Acceptance: `ProbeLoopScope` emits exactly one aggregated event per loop execution (`IterationCount`, total elapsed, `AvgIterationMs`, `MaxIterationMs`) preserving `continue`, `break`, `return`, and exceptions.
- [x] **T3.5 Implement `branch` and `counter` probes**
  - Acceptance: Lightweight `RecordBranchHit` / `RecordCounter` across `if`, `else if`, `else`, `switch` cases, and method/line counters.
- [x] **T3.6 Verify with unit tests & end-to-end iterative drill-down test on `Probe.Sample.Api`**
  - Acceptance: `Probe.Roslyn.Tests` (11/11), `Probe.IntegrationTests` (5/5), `Probe.Core.Tests` (15/15), `Probe.Runtime.Tests` (8/8) — 39/39 passed, 0 warnings.

## Phase 4 — Enterprise Application Support (Next)

- [ ] **T4.1 Multi-project solution instrumentation & cross-project reference handling**
- [ ] **T4.2 ASP.NET Core & Blazor Server code-behind lifecycle instrumentation (`samples/Probe.Sample.Blazor`)**
- [ ] **T4.3 Distributed tracing correlation via `System.Diagnostics.Activity` / W3C Trace Context / OpenTelemetry**
- [ ] **T4.4 Visual Studio debugging workflow (Workflow B: isolated `.sln` + F5 + live collector attachment)**
