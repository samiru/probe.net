# Probe.NET Architecture

## Overview

Probe.NET is a standalone, deterministic .NET diagnostic toolkit designed primarily for AI coding agents (and usable directly by developers) to iteratively instrument C# source code, build isolated instrumented binaries, collect structured runtime telemetry, and analyze performance bottlenecks without modifying the original source tree.

## Verified Development Environment

- **OS**: Windows 11 (`win-x64`), PowerShell
- **Installed .NET SDKs**: `11.0.101` (MSBuild `18.12.4`), `9.0.321`
- **Installed .NET Runtimes & Targeting Packs**: `net8.0` (`8.0.34`), `net9.0` (`9.0.23`), `net10.0` (`10.0.16`), `net11.0` (`11.0.1`), `netstandard2.1`
- **Toolkit TFM**: `net10.0` (current supported .NET LTS release)
- **Runtime TFM (`Probe.Runtime`)**: `net8.0` (zero external NuGet dependencies; forward-compatible with `.NET 8`, `9`, `10`, and `11` target applications)
- **Roslyn Stack**: `Microsoft.CodeAnalysis.CSharp` `5.0.0`, `Microsoft.CodeAnalysis.CSharp.Workspaces` `5.0.0`, `Microsoft.CodeAnalysis.Workspaces.MSBuild` `5.0.0`, `Microsoft.Build.Locator` `1.7.8`

## Architectural Principles

1. **Zero mutation of original source**: Original Git working trees and uncommitted developer changes are read-only inputs. All instrumentation happens in disposable isolated workspaces.
2. **Semantic accuracy over coverage**: Roslyn `SemanticModel` drives target resolution and transformation eligibility. Unsupported constructs (iterators, `ref` returns, `unsafe`, `async void`, etc.) are explicitly skipped and reported rather than rewritten unsafely.
3. **Separation of concerns**: Static analysis/rewriting (`Probe.Roslyn`), isolated building (`Probe.Build`), in-process measurement (`Probe.Runtime`), session storage/IPC (`Probe.Collector`), post-hoc analytics (`Probe.Analysis`), and user/agent interface (`Probe.Cli`) are cleanly decoupled.
4. **Privacy by default**: No argument values, return values, HTTP bodies, headers, SQL parameters, connection strings, or exception messages are captured by default.
5. **Measured overhead & data quality**: Dropped events, incomplete spans, and instrumentation overhead are first-class reported metrics.
6. **Progressive disclosure for AI agents**: CLI outputs compact summaries (hotspots + `unexplainedElapsedMs` + available finer-grained probe types) so agents drill down iteratively without ingesting raw traces.

## Solution Layout

```text
src/
  Probe.Core/        Domain models, JSON plan schema & validation, probe manifest, telemetry DTOs
  Probe.Runtime/     Zero-dependency injected runtime (ProbeScope, AsyncLocal correlation, bounded channel JSONL writer)
  Probe.Roslyn/      MSBuildWorkspace loader, symbol inspector, plan matcher, CSharpSyntaxRewriter
  Probe.Build/       Isolated workspace cloning, Probe.Runtime injection, dotnet build runner, staleness checks
  Probe.Collector/   Session store, JSONL reader, instrumented process launcher (Phase 2: named pipe IPC)
  Probe.Analysis/    Call tree builder, interval-union exclusive time calculator, hotspot ranker, exporters
  Probe.Cli/         Deterministic `probe` CLI with human-readable and strict JSON output

tests/
  Probe.Core.Tests/
  Probe.Roslyn.Tests/
  Probe.Runtime.Tests/
  Probe.IntegrationTests/
  Probe.Benchmarks/

samples/
  Probe.Sample.Api/
  Probe.Sample.Blazor/

docs/
  architecture.md
  instrumentation.md
  cli.md
  agent-workflow.md
  limitations.md
```

## End-to-End Data Flow (Phase 1 Vertical Slice)

```mermaid
flowchart LR
    Sln["Target Solution / Project (read-only)"] --> Inspect["Probe.Roslyn (Inspect & Match Plan)"]
    Plan["plan.json"] --> Inspect
    Inspect --> Rewrite["MethodProbeRewriter (CSharpSyntaxRewriter + SemanticModel)"]
    Rewrite --> Build["Probe.Build (Isolated Workspace + Inject Probe.Runtime.dll + dotnet build)"]
    Build --> Run["Probe.Collector (Launch Instrumented App)"]
    Run --> Runtime["Probe.Runtime (AsyncLocal + Bounded Channel)"]
    Runtime --> Jsonl["Session Directory (manifest.json + events-*.jsonl + stats-*.json)"]
    Jsonl --> Analyze["Probe.Analysis (Call Tree + Interval-Union Exclusive Time + Hotspots)"]
    Analyze --> Cli["Probe.Cli (Human / JSON / Markdown)"]
```

## Key Component Designs

### 1. Instrumentation Model (`Probe.Core`)
- Declarative JSON plan (`version: 1`) supporting selectors by `project`, `assembly`, `namespace`, `type`, `method`, `signature`, `file`, `lines`, `nodeKind`, `probeId`, plus `exclude` globs and privacy-first `options`.
- Static probe metadata (`ProbeManifest`) stores symbol identities, file paths, line ranges, source SHA-256 checksums, and `availableProbeTypes` once per build so runtime event records remain compact.

### 2. Roslyn Transformation (`Probe.Roslyn`)
- Uses `MSBuildLocator.RegisterDefaults()` and `MSBuildWorkspace` to load solutions/projects with full semantic models.
- Phase 1 implements `MethodProbeRewriter` for synchronous methods and `async Task`/`Task<T>`/`ValueTask`/`ValueTask<T>` methods (both block-bodied and safe expression-bodied).
- Wraps method bodies in a `struct`-based `ProbeScope` with `try / catch (OperationCanceledException) / catch (Exception) / finally` using bare `throw;` to preserve stack traces, evaluation order, synchronization context, and local `using` scopes without introducing extra async state machines.
- Uses `#line` directives to preserve original file/line mappings in stack traces and PDBs.
- Validates the rewritten compilation in-memory with Roslyn before emitting files to the isolated workspace.
- Explicitly detects and skips unsupported constructs (`yield`, `IAsyncEnumerable`, `ref` returns, `ref struct` locals/params where unsafe, `unsafe`, `async void`, abstract/extern/partial without body, compiler-generated methods, non-async `ValueTask` pass-throughs, already-instrumented methods).

### 3. Isolated Build Workspace (`Probe.Build`)
- Copies target solution/projects (including uncommitted working-tree edits and ancestor `Directory.Build.props`, `Directory.Build.targets`, `Directory.Packages.props`, `global.json`, `NuGet.Config`) into a disposable workspace directory outside the Git working tree (default: `%LOCALAPPDATA%\probe-net\workspaces\<session>` or configurable `--workspace`).
- Copies `Probe.Runtime.dll` into `_probe_runtime/` inside the isolated workspace and injects an explicit `<Reference Include="Probe.Runtime"><HintPath>...</HintPath></Reference>` into instrumented `.csproj` files (compatible with Central Package Management and offline builds).
- Overwrites only the instrumented `.cs` files inside the isolated workspace and compiles via `dotnet build`.

### 4. Runtime Telemetry, Async Correlation & Live IPC (`Probe.Runtime`)
- `ProbeScope` is a `struct` (zero heap allocation when disabled: measured **25.7 ns/call** globally disabled and **55.0 ns/call** selectively disabled in Debug builds).
- Uses `Stopwatch.GetTimestamp()` for monotonic durations and `DateTime.UtcNow.Ticks` for cross-process correlation.
- Uses `AsyncLocal<InvocationFrame?>` with immutable `InvocationFrame` records so nested `await`s and parallel `Task.WhenAll` branches accurately preserve parent-child relationships without sibling corruption.
- Non-blocking writes to a bounded `Channel<ProbeEventRecord>` (`BoundedChannelFullMode.Wait` + `TryWrite`) drained by a dedicated background thread writing JSONL and/or streaming over a user-scoped named pipe (`ProbeIpcClient`, `PipeOptions.CurrentUserOnly`).
- Supports dynamic per-probe enable/disable flags and live recording pause/resume pushed over the runtime pipe without restarting the target process, with atomic `hello` / `hello_ack` startup synchronization.

### 5. Local Collector & Multi-Process Sessions (`Probe.Collector`)
- `ProbeCollectorServer` exposes two user-scoped named pipes (`<prefix>-control` and `<prefix>-runtime`) with `PipeOptions.CurrentUserOnly`.
- Accepts multiple concurrent instrumented processes into a single investigation session (`events-<pid>.jsonl`, `stats-<pid>.json`, `markers.jsonl`, merged `manifest.json`).
- Supports `start`, `stop`, `pause`, `resume`, `clear`, `mark`, `status`, `processes`, and live wildcard probe control (`probes.list`, `probes.enable`, `probes.disable`, `probes.reset`).

### 6. Analysis Engine (`Probe.Analysis`)
- Builds call trees from `InvocationId` / `ParentInvocationId` and `TraceId` / `SpanId` / `ParentSpanId`.
- Calculates **exclusive elapsed time** via the **union of child execution intervals** clamped to the parent interval—never naive subtraction of child duration sums—so concurrent `Task.WhenAll` children are handled accurately.
- Reports `parallelOverlapMs`, `unexplainedElapsedMs`, percentiles (`Min`, `Mean`, `Median`, `P90`, `P95`, `P99`, `Max`), exception/cancellation counts, `droppedEvents`, and `incompleteSpans`.
- Provides chronological `TimelineReport` (interleaving spans and `ScenarioMarker`s) and `SessionComparisonReport` (`improved`/`regressed`/`unchanged`/`added`/`removed`) for before/after optimization verification.
- Distinguishes observed elapsed wall-clock metrics from CPU time or inferred causes.
