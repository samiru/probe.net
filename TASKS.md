# Probe.NET Tasks

## Phase 0 — Technical Feasibility (Complete)

- [x] **T0.1 Inspect development environment**
- [x] **T0.2 Author architectural and planning documents**
- [x] **T0.3 Scaffold solution and verify build/restore**
- [x] **T0.4 Validate Roslyn MSBuildWorkspace + Method rewriting + AsyncLocal correlation**

## Phase 1 — Working Vertical Slice (Complete)

- [x] **T1.1 Implement `Probe.Core` models, plan schema, validation, and checksums**
- [x] **T1.2 Implement `Probe.Runtime` scope, AsyncLocal correlation, and bounded JSONL writer**
- [x] **T1.3 Implement `Probe.Roslyn` inspector, plan matcher, and `MethodProbeRewriter`**
- [x] **T1.4 Implement `Probe.Build` isolated workspace and MSBuild runner**
- [x] **T1.5 Implement `Probe.Collector` session store and instrumented process runner**
- [x] **T1.6 Implement `Probe.Analysis` call tree, interval-union exclusive time, and hotspot engine**
- [x] **T1.7 Implement `Probe.Cli` deterministic `probe` CLI**
- [x] **T1.8 Build `samples/Probe.Sample.Api` and end-to-end `Probe.IntegrationTests`**
- [x] **T1.9 Update documentation, `README.md`, and `PROJECT_STATE.md` and commit Phase 1**

## Phase 2 — Dynamic Probe Control & Local Collector (Complete)

- [x] **T2.1 Extend `Probe.Core` with IPC protocol contracts, scenario markers, and comparison models**
  - Acceptance: `ProbePipeNaming`, `ScenarioMarker`, `ConnectedProcessInfo`, `RuntimeProbeState`, `CollectorStatus`, `CollectorControlRequest`, `CollectorControlResponse`.
- [x] **T2.2 Implement user-scoped named-pipe IPC client and live recording/probe control in `Probe.Runtime`**
  - Acceptance: `ProbeIpcClient` (`PipeOptions.CurrentUserOnly`), atomic `hello` / `hello_ack` startup sync, fail-safe disconnect/reconnect, live `set_recording` and `set_probes` handling without process restart.
- [x] **T2.3 Implement multi-process `ProbeCollectorServer` & `ProbeCollectorClient` in `Probe.Collector`**
  - Acceptance: Concurrent multi-process runtime pipe + CLI control pipe, per-process JSONL & stats, `markers.jsonl`, manifest merging, live wildcard probe filtering (`--id`, `--method`, `--type`, `--namespace`, `--project`).
- [x] **T2.4 Implement `timeline` and `compare` in `Probe.Analysis`**
  - Acceptance: `TimelineAndComparisonEngine.BuildTimeline` (spans + scenario markers) and `Compare` (`improved`/`regressed`/`unchanged`/`added`/`removed`), verified in `Probe.Core.Tests` (15/15).
- [x] **T2.5 Add Phase 2 CLI commands to `Probe.Cli`**
  - Acceptance: `probe collect serve|start|stop|pause|resume|clear|mark|status|processes`, `probe probes list|enable|disable|reset`, `probe timeline`, `probe compare`, `probe run --pipe|--attach`.
- [x] **T2.6 Write Phase 2 unit tests, live multi-process IPC integration tests, and disabled-probe overhead measurement**
  - Acceptance: All 32/32 tests pass (`Probe.Core.Tests` 15, `Probe.Runtime.Tests` 8, `Probe.Roslyn.Tests` 5, `Probe.IntegrationTests` 4). Measured disabled-probe overhead: 25.7 ns/call globally disabled, 55.0 ns/call selectively disabled, 0 bytes allocated.
- [x] **T2.7 Update `ARCHITECTURE.md`, `DECISIONS.md`, `ROADMAP.md`, `PROJECT_STATE.md`, `docs/`, and `README.md`**

## Phase 3 — Fine-Grained Instrumentation (Next)

- [ ] **T3.1 Implement `await` probes (preserving `ConfigureAwait`, cancellation, exceptions, evaluation order, and `ValueTask` single-consumption)**
- [ ] **T3.2 Implement `invocation` probes (zero closure/delegate allocations)**
- [ ] **T3.3 Implement `block` and `statement` probes (with scope, variable lifetime, and control-flow validation)**
- [ ] **T3.4 Implement `loop` probes (aggregated iteration count, total/avg/max duration without per-iteration event storms)**
- [ ] **T3.5 Implement `branch` and `counter` probes**
