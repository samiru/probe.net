# Probe.NET Tasks

## Phase 0 — Technical Feasibility (Complete)
- [x] **T0.1–T0.4**: Environment inspection, architecture docs, solution scaffolding, Roslyn/MSBuild/AsyncLocal feasibility.

## Phase 1 — Working Vertical Slice (Complete — commit `41a2df2`)
- [x] **T1.1–T1.9**: `Probe.Core`, `Probe.Runtime`, `Probe.Roslyn`, `Probe.Build`, `Probe.Collector`, `Probe.Analysis`, `Probe.Cli`, `Probe.Sample.Api`, end-to-end integration tests, `README.md`.

## Phase 2 — Dynamic Probe Control & Local Collector (Complete — commit `efde2ee`)
- [x] **T2.1–T2.7**: User-scoped dual named-pipe IPC (`PipeOptions.CurrentUserOnly`), `hello_ack` atomic startup sync, multi-process collector server/client, `probe collect`, `probe probes`, `probe timeline`, `probe compare`.

## Phase 3 — Fine-Grained Instrumentation (Complete — commit `28b4951`)
- [x] **T3.1–T3.6**: `await`, `invocation`, `loop` (`ProbeLoopScope`), `branch`, `block` (`AnalyzeDataFlow` scope validation), `statement`, and `counter` probes.

## Phase 4 — Enterprise Application Support (Complete — commit `75f92c9`)
- [x] **T4.1–T4.4**: Multi-project `Probe.Sample.Enterprise.sln`, Blazor Server code-behind instrumentation & `BlazorDiagnosticsAnalyzer` (`samples/Probe.Sample.Blazor`), W3C `Activity`/`ActivitySource` distributed HTTP tracing, Visual Studio F5 workflow (`--vs-profile`, `prepare-vs`, `docs/visual-studio.md`).

## Phase 5 — Advanced Diagnostics & Ecosystem (Complete)

- [x] **T5.1 Runtime EventListener / EventCounter diagnostics correlation (`--diagnostics`)**
  - Acceptance: `ProbeDiagnosticsListener` captures `System.Runtime` CPU, GC heap, Gen 0/1/2, allocation rate, lock contention, thread pool, and exception counters without elevated privileges or external packages; `SessionAnalyzer` correlates into `runtimeDiagnostics`.
- [x] **T5.2 Safe opt-in `value` probes**
  - Acceptance: `CompositeProbeRewriter` + `ProbeScope.RecordValue` safely captures numeric, boolean, string length, array/collection count, and null-check metadata without enumerating `IEnumerable<T>` or evaluating arbitrary expressions.
- [x] **T5.3 Stdio JSON-RPC 2.0 MCP server (`probe mcp`)**
  - Acceptance: `ProbeMcpServer` implements `initialize`, `ping`, `tools/list` (14 tools), and `tools/call` over Probe.NET's deterministic CLI/application services; verified in automated JSON-RPC tests.
- [x] **T5.4 Playwright browser-paint correlation (`probe playwright import`)**
  - Acceptance: Imports Playwright `BrowserPaintMeasurement` JSON into sessions (`playwright.json` + timeline markers) and reports `BrowserActionToPaintMs`, `ServerMeasuredMs`, and `ClientAndNetworkDeltaMs`.
- [x] **T5.5 Performance benchmark suite (`tests/Probe.Benchmarks`) with published measured overhead**
  - Acceptance: Executed in Release mode across all 6 scenarios (uninstrumented, globally disabled, selectively disabled, enabled without/with W3C `Activity`, 64-worker concurrent async); real measured numbers published in `docs/benchmarks.md` and `README.md`.
- [x] **T5.6 Razor `.g.cs` & Hot Reload technical investigation**
  - Acceptance: Findings, constraints, and recommended strategies documented in `docs/razor-and-hot-reload.md`.

## Phase 6 — Correctness & Safe Workspace Handling (Complete)

- [x] **P0 Protect workspaces before any destructive operation**
  - Acceptance: Shared `WorkspacePathPolicy`, canonical-path-bound ownership markers (`.probe-workspace.json` / `.probe-session.json`), compute `copyRoot` before any write/delete, stage-and-swap rebuilds, preview-only bare `probe clean`, skip unowned siblings on bulk cleanup, nonzero JSON refusal errors, covered by `WorkspacePathPolicyTests` & `WorkspaceSafetyIntegrationTests`.
- [x] **P1 Make browser-to-server correlation honest**
  - Acceptance: `BrowserCorrelationStatus`, `StatusReason`, nullable `ServerSpanEnvelopeMs` & `ResidualMs` (explicit `null` in JSON, `unknown` in CLI/Markdown), never falls back to full session duration, never clamps negative residual to zero, covered by `BrowserCorrelationTests` & `Phase5EcosystemTests`.
- [x] **P1 Preserve C# semantics across source rewrites**
  - Acceptance: Reproduced `@event` escaped keyword failure before fixing; preserved identifier tokens via Roslyn syntax construction and escaped keyword parameters in value probes; full differential test matrix (original vs. disabled vs. enabled) in `DifferentialRewriterTests`.
- [x] **P2 Validate agent-led Blazor investigation & Release overhead**
  - Acceptance: `Phase6BlazorVerificationTests` runs coarse -> fine drill-down strictly via MCP with independent timer, `#line` verification, and uncommitted change preservation; Release benchmarks in `tests/Probe.Benchmarks` report samples, median, P95, allocations, dropped events, and tight-loop overhead.
