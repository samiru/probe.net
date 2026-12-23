# Probe.NET Architectural Decisions

## ADR-001: Target Framework Selection (`net10.0` for Toolkit, `net8.0` for `Probe.Runtime`)
- **Context**: The machine has .NET SDK `11.0.101` and `9.0.321`, with runtimes and targeting packs for `net8.0`, `net9.0`, `net10.0`, and `net11.0`. The prompt specifies a supported .NET LTS SDK and targeting enterprise apps across modern .NET versions.
- **Decision**:
  - Toolkit libraries, CLI, and tests target `net10.0` (active .NET LTS).
  - `Probe.Runtime` targets `net8.0` with **zero external NuGet dependencies**.
- **Trade-offs**: Targeting `net8.0` for `Probe.Runtime` ensures the compiled `Probe.Runtime.dll` can be referenced directly by `.NET 8`, `9`, `10`, and `11` target projects without TFM downgrade errors or NuGet dependency conflicts.

## ADR-002: Injecting `Probe.Runtime` via Direct `<Reference>` in Isolated Builds
- **Context**: Target enterprise solutions frequently use Central Package Management (`Directory.Packages.props`), private NuGet feeds, or offline environments. Adding a `<PackageReference>` could fail restore or violate CPM rules.
- **Decision**: Copy the pre-built `Probe.Runtime.dll` (and `.pdb`) into `<workspace>/_probe_runtime/` and inject a direct `<Reference Include="Probe.Runtime"><HintPath>...</HintPath></Reference>` into each instrumented `.csproj` inside the isolated workspace.
- **Trade-offs**: Works cleanly with CPM, `NuGet.config`, offline builds, and multi-project solutions without requiring local NuGet feed packaging. Requires `Probe.Runtime` to remain zero-dependency.

## ADR-003: Method Instrumentation Pattern (`struct ProbeScope` + `try/catch/finally` + `#line`)
- **Context**: A bare `using var scope = ProbeScope.Enter(...)` cannot observe whether a method exited due to cancellation (`OperationCanceledException`) or an unhandled exception without intercepting exceptions.
- **Decision**: Rewrite eligible method bodies to:
  ```csharp
  var __probe_0001 = global::Probe.Runtime.ProbeScope.Enter("p-0001");
  try
  {
      // original body statements
  }
  catch (global::System.OperationCanceledException __probe_ex_0001)
  {
      __probe_0001.RecordCanceled(__probe_ex_0001);
      throw;
  }
  catch (global::System.Exception __probe_ex_0001)
  {
      __probe_0001.RecordException(__probe_ex_0001);
      throw;
  }
  finally
  {
      __probe_0001.Dispose();
  }
  ```
- **Alternatives Considered**:
  1. `using var` only: simpler syntax, but cannot capture exception or cancellation outcome.
  2. Wrapping method body in an `async` lambda: introduces extra heap allocations, closures, and async state machines—violating design principles.
- **Trade-offs**: Zero heap allocations for `ProbeScope` (it is a `struct`), bare `throw;` preserves original stack traces, no extra async state machines, preserves `using var` scoping inside the `try` block, and works identically for sync and `async` methods.

## ADR-004: Non-Async `Task`/`ValueTask`-Returning Pass-Through Methods
- **Context**: A method like `public Task<Order> GetAsync(int id) => _repo.GetAsync(id);` without the `async` keyword returns a `Task` synchronously before the async operation completes. Wrapping only its synchronous return with `try/finally` would measure microseconds instead of the actual operation duration.
- **Decision**:
  - In Phase 1, non-async methods returning `Task` / `Task<T>` use a lightweight continuation hook (`ProbeScope.TrackTask(scope, task)`) only when safe, OR if the method has complex multiple returns / returns `ValueTask`/`ValueTask<T>` without `async`, it is explicitly detected via `SemanticModel` and skipped with a clear diagnostic (`NonAsyncTaskPassThrough` / `NonAsyncValueTaskPassThrough`) rather than producing misleading durations or double-consuming a `ValueTask`.
  - Actually, for maximum safety and zero risk of altering `Task` return semantics in Phase 1: any non-async method returning `ValueTask`/`ValueTask<T>` is explicitly skipped (`NonAsyncValueTaskPassThrough`); non-async methods returning `Task`/`Task<T>` are explicitly skipped (`NonAsyncTaskPassThrough`) in Phase 1 unless rewritten in Phase 3 with explicit await/continuation instrumentation. This strictly upholds "Prefer skipping an unsafe transformation over producing incorrect measurements or changing program behavior."
- **Trade-offs**: Slightly narrower automatic coverage on thin pass-through wrappers in Phase 1, in exchange for 100% honest elapsed measurements and zero `ValueTask` misuse.

## ADR-005: Exclusive Elapsed Time via Child Interval Union
- **Context**: Under `Task.WhenAll`, the sum of child durations frequently exceeds the parent's wall-clock duration. Naive `parent - sum(children)` produces negative numbers.
- **Decision**: Clamp every direct child span `[start, end]` to the parent interval `[pStart, pEnd]`, merge overlapping intervals, sum the merged union duration (`childrenUnion`), and compute `exclusiveElapsed = parentDuration - childrenUnion`. Also report `parallelOverlap = sum(clampedChildren) - childrenUnion`.
- **Trade-offs**: Strictly non-negative, accurately quantifies unexplained wall-clock time under concurrency, and avoids mislabeling wall-clock remainder as CPU time.

## ADR-006: Isolated Workspace Location Outside Original Git Repository
- **Context**: Putting generated workspaces inside the target repo risks polluting `git status` or inheriting unintended parent MSBuild props unless carefully excluded.
- **Decision**: Default isolated workspaces to `<TempOrLocalAppData>/probe-net/workspaces/<sessionId>` (overridable via `--workspace`). Copy the target solution root (excluding `.git`, `bin`, `obj`, `.vs`) and any ancestor `Directory.Build.props`, `Directory.Build.targets`, `Directory.Packages.props`, `global.json`, and `NuGet.Config` so MSBuild evaluation matches the original repo while leaving the original working tree 100% untouched.

## ADR-007: Zero-Dependency Deterministic CLI Parser vs External Beta Packages
- **Context**: `System.CommandLine` is not present in the local offline NuGet cache and historically underwent breaking API churn across beta/RC releases; the prompt allows `System.CommandLine or an equivalent maintained CLI library`.
- **Decision**: Implemented a clean, strongly-typed zero-dependency command router (`CommandLineParser` + `ProbeCliApp`) isolated in `Probe.Cli` while keeping all domain/application services in their respective libraries.
- **Trade-offs**: Deterministic `--json` / `--` pass-through handling, zero external CLI package risk, and trivial to wrap with `System.CommandLine` or an MCP server later.

## ADR-008: `MSBuildWorkspace` Named-Pipe Fallback in Restricted Sandboxes
- **Context**: During Phase 0 feasibility testing, `Microsoft.CodeAnalysis.Workspaces.MSBuild` `5.0.0` launches an out-of-process `BuildHost` and connects over a Windows Named Pipe (`NamedPipeClientStream`). In locked-down sandboxes where named pipes are blocked, `OpenProjectAsync` throws `UnauthorizedAccessException`.
- **Decision**: Keep `MSBuildWorkspace` as the primary loader (for full MSBuild evaluation, NuGet refs, and source generators on normal developer machines). Catch `UnauthorizedAccessException` specifically and fall back to a Roslyn `AdhocWorkspace` loader (`MsBuildWorkspaceLoader.OpenWithAdhocFallback`) that parses `.sln`/`.slnx`/`.csproj`, project references, framework + ASP.NET Core targeting packs, implicit global usings, and source files, logging a diagnostic notice.
- **Trade-offs**: Enables deterministic static analysis and rewriting both on standard developer machines and inside strict sandboxed CI/agent environments.

## ADR-009: Sanitize `MSBuildLocator` Environment Variables for Child `dotnet build` Processes
- **Context**: When `MSBuildLocator` registers an SDK inside the host process (e.g. during `probe inspect`/`instrument` or combined integration tests), it sets `MSBUILD_EXE_PATH`, `MSBuildSDKsPath`, `MSBuildExtensionsPath`, and related variables in the host environment. Child `dotnet build` processes inherit these variables and can load the wrong SDK version (`NETSDK1045`).
- **Decision**: Explicitly strip all `MSBuildLocator`-injected environment variables from `ProcessStartInfo.Environment` before spawning `dotnet build` in `IsolatedWorkspaceBuilder`, and stop ancestor `Directory.Build.*`/`global.json` discovery at the `.git` repository root.
- **Trade-offs**: Guarantees isolated builds use the target solution's own SDK resolution rules cleanly.

## ADR-010: User-Scoped Dual Named Pipes and `hello_ack` Startup Sync for Local Collector IPC
- **Context**: Phase 2 requires multi-process live telemetry collection and dynamic probe enable/disable without restarting target applications, while restricting access to the current OS user and keeping `Probe.Runtime` zero-dependency.
- **Decision**:
  - Use two user-scoped named pipes per collector instance (`<prefix>-control` for CLI request/response and `<prefix>-runtime` for full-duplex NDJSON streams to connected instrumented processes), created with `PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous`.
  - Default pipe prefix derives from SHA-256 of `<UserDomain>\<UserName>` (`probe-net-<hash>`), overridable via `--pipe` or `PROBE_PIPE_NAME` for parallel test isolation.
  - On connect, `ProbeIpcClient` sends `hello` and waits up to 250 ms for an atomic `hello_ack` carrying `{ recording, sessionId, disabledProbes }` so even short-lived processes honor active probe filters before their first instrumented call; if no collector is listening, it proceeds fail-safely and retries in the background.
- **Trade-offs**: Zero external dependencies in `Probe.Runtime`, OS-enforced per-user ACLs on Windows and Unix, supports arbitrary concurrent processes per session, and avoids race conditions on short-lived target runs.

## ADR-011: Zero-Closure Statement-Level Rewriting and Data-Flow Validation for Fine-Grained Probes
- **Context**: Instrumenting `await`, `invocation`, `loop`, `branch`, `block`, and `statement` probes inside method bodies can easily introduce subtle bugs if implemented naively (closure/delegate allocations, broken `ConfigureAwait`, double-consumed `ValueTask`, altered evaluation order, shortened `using var` disposal, or local variables trapped inside newly introduced `{ ... }` blocks).
- **Decision**:
  - Implement `CompositeProbeRewriter` using statement-level `struct` scopes (`ProbeScope` and `ProbeLoopScope`) with zero lambda/delegate/closure allocations and zero extra async state machines.
  - For single-declarator `var x = await expr;` and `var x = foo();`, split into `<ExplicitType> x;` in the outer block followed by a scoped `try/catch/finally` assignment (`x = await expr;`), after verifying via `SemanticModel` that the local is not `ref`, `ref struct`, anonymous, `using`, or declaring `out var`/pattern variables.
  - Explicitly skip complex embedded awaits (`ComplexAwaitContext`) and `out var` invocations (`DeclaresOutOrPatternVariable`).
  - For line-range `block` probes, validate variable lifetimes via `SemanticModel.AnalyzeDataFlow` and skip if any declared local escapes (`BlockVariableEscapesScope`) or if `using var` disposal would be shortened (`BlockUsingLifetime`).
  - For `loop` probes (`for`, `foreach`, `while`, `do-while`), use stack-allocated `ProbeLoopScope` (`BeginIteration` / `EndIteration` in `try/finally`) to emit exactly **one** aggregated event per loop execution (`IterationCount`, total elapsed, `MaxIterationMs`), preserving `continue`, `break`, `return`, and exceptions.
- **Trade-offs**: Strictly preserves C# semantics and avoids per-iteration event storms, intentionally skipping ambiguous sub-expression awaits rather than risking behavioral changes.

## ADR-012: Standard `Activity` / `ActivitySource` W3C Propagation and Cross-Process Stitching
- **Context**: Enterprise Blazor -> HTTP -> API investigations require correlating spans across processes without introducing external OpenTelemetry package dependencies into `Probe.Runtime` and without leaking internal diagnostic headers to untrusted external services.
- **Decision**:
  - Expose `ProbeRuntime.ActivitySource` (`"Probe.Runtime"`) so apps already running OpenTelemetry can subscribe via `.AddSource("Probe.Runtime")`.
  - When `EnableActivityPropagation` is active, `ProbeScope.Enter` starts a W3C `Activity` (via `ActivitySource` if listened to, or lightweight local `Activity` for `method` scopes) so .NET's built-in `HttpClient` `DiagnosticsHandler` propagates ONLY standard W3C `traceparent` headers and ASP.NET Core parses incoming `traceparent` into `Activity.Current`.
  - On cross-process entry spans, `ProbeScope` records `TraceId` and remote `ParentSpanId` from `Activity.Current`. `SessionAnalyzer` stitches cross-process child spans by `(TraceId, ParentSpanId)`, keeps monotonic exclusive-time subtraction strictly same-process to avoid cross-process clock skew, and surfaces `DistributedTraces` with explicit remote visibility notes.
- **Trade-offs**: Zero external dependencies in `Probe.Runtime`, standards-compliant W3C propagation, automatic OpenTelemetry compatibility, and honest visibility boundaries.

## ADR-013: Shared Workspace Path Safety, Ownership Policy & Honest Browser Correlation (Phase 6)
- **Context**: A static security & correctness review of commit `9e5deb2` identified three high-priority risks:
  1. `IsolatedWorkspaceBuilder` deleted an existing `--workspace` destination before computing the source copy root, and bare `probe clean` deleted workspace directories without ownership checks or explicit opt-in.
  2. `BuildBrowserCorrelations` initialized server time from total session duration and clamped negative `browser - server` deltas to zero.
  3. `CompositeProbeRewriter` used `Identifier.ValueText` / `param.Name`, stripping `@` from escaped C# keywords (e.g. `var @event = await ...`).
- **Decision**:
  - Introduce `WorkspacePathPolicy` (shared by `Probe.Build`, `Probe.Collector`, `Probe.Cli`, and `ProbeMcpServer`): compute `copyRoot` first; reject filesystem roots, protected home/temp/managed roots, source trees, ancestors, nested destinations, invalid session identifiers, and symlink/junction ancestors; write canonical-path-bound `.probe-workspace.json` / `.probe-session.json` ownership markers; stage rebuilds in a fresh sibling directory before swapping; make bare `probe clean` preview-only and skip unowned directories on bulk cleanup.
  - Replace `ServerMeasuredMs`/`ClientAndNetworkDeltaMs` with explicit `BrowserCorrelationStatus` (`Matched`, `MissingTraceId`, `UnmatchedTraceId`, `InconsistentWindow`), `StatusReason`, and nullable `ServerSpanEnvelopeMs` / `ResidualMs` (always serialized via `JsonIgnoreCondition.Never` so `null` is never conflated with `0.0`).
  - Preserve original identifier tokens via Roslyn syntax construction (`SyntaxFactory.VariableDeclarator(declarator.Identifier.WithoutTrivia())`) and escape keyword parameter names in `value` probes.
- **Trade-offs**: Breaking schema refinement on `BrowserCorrelationEntry` (documented in `docs/playwright.md`) in exchange for truthful, non-misleading telemetry and ironclad filesystem safety.

## ADR-014: Roslyn Source Rewriting in Isolated Workspaces vs. Visual Studio Profilers / IL Rewriting
- **Context**: Visual Studio and .NET already provide `VSDiagnostics.exe` / VS Instrumentation Profiler, ETW/`EventPipe` (`dotnet-trace`), `TraceEvent`, `ICorProfilerCallback`, and IL rewriters (`Mono.Cecil`, Fody). Why build Probe.NET on Roslyn C# source rewriting in an isolated workspace instead?
- **Decision**: Keep Roslyn semantic C# source rewriting + isolated workspaces + a zero-dependency local named-pipe collector as Probe.NET's core architecture, explicitly positioning it as complementary to ETW / VS profilers rather than a replacement.
- **Alternatives Considered**:
  1. **Wrapping `VSDiagnostics.exe` / `.diagsession` / `dotnet-trace` (ETW / EventPipe)**: Best zero-build compatibility and visibility into third-party libraries (EF Core, ASP.NET Core, GC/JIT), but operates at method/sampling boundaries only, lacks declarative sub-method `await`/`loop`/`branch`/`block` plans, lacks live zero-restart probe toggling and scenario clearing, and `.diagsession` is UI-centric / Visual Studio-bound.
  2. **IL rewriting (`Mono.Cecil` MSBuild task or `ICorProfilerCallback`)**: Avoids cloning source trees and handles complex MSBuild/Razor pipelines more easily, but reconstructing C# control-flow semantics (`await` splits, `foreach`/`for` loop aggregation, `if`/`switch` branches, `using var` lifetime safety, and accurate `#line` F5 debugging) at the IL level is substantially more fragile and harder to preview deterministically before execution.
- **Trade-offs**:
  - **Gained**: Declarative `plan.json` with deterministic `plan preview` and explicit skip diagnostics, semantic sub-method probes (`await`, `loop`, `branch`, `block`, `invocation`, `counter`, safe `value`), clean `#line`-mapped Visual Studio F5 debugging, live zero-restart probe toggling over named pipes, untouched original Git trees, and compact JSON/MCP output for any external AI agent.
  - **Accepted costs**: Requires an isolated build of the target solution, covers only instrumented own-source code (relying on `unexplainedElapsedMs` + `System.Runtime` counters for external calls), and incurs `~1 µs` per enabled probe call. Users are guided toward a hybrid workflow: VS CPU Usage / `dotnet-trace` for coarse discovery, Probe.NET for surgical sub-method investigation and `probe compare` verification.
