# Known Limitations & Scope Boundaries (Phase 4)

## Instrumentation Coverage
- Phases 1–4 implement `method`, `await`, `invocation`, `loop`, `branch`, `block`, `statement`, and `counter` probes across single- and multi-project solutions including Blazor `.razor.cs` code-behind files. Safe opt-in `value` probes and Razor `.razor` generated `.g.cs` instrumentation are scheduled for Phase 5.
- Correctness is prioritized over coverage: complex embedded awaits (e.g. `if (await ...)`), invocations declaring `out var`/pattern variables, block slices whose local variables escape scope or shorten `using var` disposal, non-async `Task`/`ValueTask` pass-through methods, and unsupported constructs (`yield`, `IAsyncEnumerable`, `ref` returns, `ref struct`, `unsafe`, `async void`, `goto`, compiler-generated, bodyless declarations) are explicitly skipped and reported in `manifest.skipped`.
- Dynamic probe control (`probe probes enable/disable/reset`) toggles probes that were already compiled into the instrumented build; inserting brand-new probes still requires `probe instrument` + `probe build`.

## Telemetry & Metrics
- Measurements represent **observed wall-clock elapsed time** (`Stopwatch.GetTimestamp()`), NOT CPU time or thread execution time.
- Exclusive/unexplained elapsed time is calculated using the **union of direct child intervals** clamped to the parent interval. Uninstrumented child work, synchronous CPU work, thread-pool queuing, and async suspension all appear in `unexplainedElapsedMs` until instrumented further or correlated with EventPipe (Phase 5).
- By default, argument values, return values, HTTP bodies/headers, SQL parameters, connection strings, and exception messages are **never captured**. Only exception type full names are recorded when `captureExceptions` is enabled.

## Environment & Tooling
- Both Roslyn `5.0.0` `MSBuildWorkspace` and the Phase 2 local collector use Windows Named Pipes (`PipeOptions.CurrentUserOnly`). In locked-down AppContainer sandboxes where named pipes are blocked, `MsBuildWorkspaceLoader` automatically falls back to an `AdhocWorkspace` loader and `ProbeRuntime` fails safely without throwing into application code.
- EventPipe CPU/GC/allocation correlation, SQLite indexing for very large sessions, Razor `.razor` generated C# instrumentation, Hot Reload, MCP server, Playwright browser-paint correlation, and `BenchmarkDotNet` suites are scheduled for Phase 5.
