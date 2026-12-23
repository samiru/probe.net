# Known Limitations, Trade-Offs & Scope Boundaries

## Comparison & Trade-Offs vs. Visual Studio / .NET Profilers

Probe.NET uses **Roslyn C# source rewriting in an isolated workspace** plus a lightweight local named-pipe collector. This architecture has intentional trade-offs compared to Visual Studio's built-in profilers (`VSDiagnostics` / Instrumentation, CPU Usage) and `dotnet-trace` / ETW:

- **Isolated build dependency:** Unlike ETW sampling (`dotnet-trace`, VS CPU Usage) or `VSDiagnostics` IL instrumentation, Probe.NET clones the solution into an isolated workspace and rebuilds it after Roslyn rewriting. Solutions with highly custom MSBuild targets, intricate external path assumptions, or heavy custom source generators may require extra care compared to zero-build profilers.
- **Own-source visibility only:** Probe.NET instruments C# source files in your solution. Time spent inside third-party NuGet libraries (EF Core, SQL drivers, serializers, ASP.NET Core middleware) is not expanded into call frames; instead it surfaces as `unexplainedElapsedMs` alongside process-wide `System.Runtime` EventCounters (`--diagnostics`).
- **Per-probe instrumentation overhead:** Enabled probes add roughly `~1.0–1.5 µs` per call (`15–37 ns` when dynamically disabled; see [docs/benchmarks.md](benchmarks.md)). Probe.NET is designed for selective, targeted investigation of suspect subsystems — never blanket instrumentation of tight hot loops across an entire solution.
- **Where Probe.NET excels:** Declarative, pre-validated JSON plans (`plan preview`), sub-method visibility (`await`, `loop`, `branch`, `block`, `invocation`, `counter`, opt-in `value`), live zero-restart probe toggling and scenario marking (`probes enable/disable`, `collect clear/pause/mark`), untouched original Git trees with `#line`-mapped Visual Studio F5 debugging, and open, compact JSON/MCP output for external AI agents.
- **Recommended hybrid workflow:** Use VS CPU Usage or `dotnet-trace` for zero-overhead coarse discovery (including third-party stacks), then use Probe.NET for surgical sub-method analysis, live scenario iteration, and deterministic before/after `probe compare` verification.

## Instrumentation Coverage
- Implements all 9 probe kinds (`method`, `await`, `invocation`, `loop`, `branch`, `block`, `statement`, `counter`, and opt-in safe `value` probes) across single- and multi-project solutions, including Blazor `.razor.cs` code-behind files.
- Inline `@code` blocks inside `.razor` files (via Razor generated `.g.cs` files) and live Hot Reload re-instrumentation are not yet implemented; see [docs/razor-and-hot-reload.md](razor-and-hot-reload.md).
- Correctness is prioritized over coverage: complex embedded awaits (e.g. `if (await ...)`), invocations declaring `out var`/pattern variables, block slices whose local variables escape scope or shorten `using var` disposal, non-async `Task`/`ValueTask` pass-through methods, and unsupported constructs (`yield`, `IAsyncEnumerable`, `ref` returns, `ref struct`, `unsafe`, `async void`, `goto`, compiler-generated, bodyless declarations) are explicitly skipped and reported in `manifest.skipped`.
- Dynamic probe control (`probe probes enable/disable/reset`) toggles probes that were already compiled into the instrumented build; inserting brand-new probes still requires `probe instrument` + `probe build`.

## Telemetry & Metrics
- Measurements represent **observed wall-clock elapsed time** (`Stopwatch.GetTimestamp()`), NOT CPU time or thread execution time.
- Exclusive/unexplained elapsed time is calculated using the **union of direct child intervals** clamped to the parent interval. Uninstrumented child work, synchronous CPU work, thread-pool queuing, and async suspension all appear in `unexplainedElapsedMs` until instrumented further or correlated with `System.Runtime` diagnostics (`--diagnostics`) or ETW/CPU profiling.
- By default, argument values, return values, HTTP bodies/headers, SQL parameters, connection strings, and exception messages are **never captured**. Only exception type full names are recorded when `captureExceptions` is enabled, and `value` probes capture only primitive/scalar values when explicitly opted in.

## Environment & Tooling
- Both Roslyn `5.0.0` `MSBuildWorkspace` and the local collector use Windows Named Pipes (`PipeOptions.CurrentUserOnly`). In locked-down AppContainer sandboxes where named pipes are blocked, `MsBuildWorkspaceLoader` automatically falls back to an `AdhocWorkspace` loader and `ProbeRuntime` fails safely without throwing into application code.
- Optional SQLite indexing for very large multi-million-event sessions is not yet implemented; sessions currently persist compact NDJSON (`events-*.jsonl`) files.
