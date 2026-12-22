# Known Limitations & Scope Boundaries (Phase 2)

## Instrumentation Coverage
- Phases 1–2 implement **method-level probes** only. Fine-grained probes (`await`, `invocation`, `block`, `statement`, `loop`, `branch`, `counter`, `value`) are validated in the plan schema and reported as `availableProbeTypes` in analysis, with rewriting scheduled for Phase 3.
- Non-async pass-through methods returning `Task`/`Task<T>` or `ValueTask`/`ValueTask<T>` are explicitly skipped (`NonAsyncTaskPassThrough` / `NonAsyncValueTaskPassThrough`) rather than reporting misleading synchronous-handoff durations or risking double consumption of a `ValueTask`.
- Unsupported language constructs (`yield` iterators, `IAsyncEnumerable`, `ref` returns, `ref struct` methods/signatures, `unsafe` code, `async void`, `goto`, compiler-generated methods, bodyless abstract/extern/partial declarations) are explicitly skipped and reported in the manifest.
- Dynamic probe control (`probe probes enable/disable/reset`) toggles probes that were already compiled into the instrumented build; inserting brand-new probes still requires `probe instrument` + `probe build`.

## Telemetry & Metrics
- Measurements represent **observed wall-clock elapsed time** (`Stopwatch.GetTimestamp()`), NOT CPU time or thread execution time.
- Exclusive/unexplained elapsed time is calculated using the **union of direct child intervals** clamped to the parent interval. Uninstrumented child work, synchronous CPU work, thread-pool queuing, and async suspension all appear in `unexplainedElapsedMs` until instrumented further or correlated with EventPipe (Phase 5).
- By default, argument values, return values, HTTP bodies/headers, SQL parameters, connection strings, and exception messages are **never captured**. Only exception type full names are recorded when `captureExceptions` is enabled.

## Environment & Tooling
- Both Roslyn `5.0.0` `MSBuildWorkspace` and the Phase 2 local collector use Windows Named Pipes (`PipeOptions.CurrentUserOnly`). In locked-down AppContainer sandboxes where named pipes are blocked, `MsBuildWorkspaceLoader` automatically falls back to an `AdhocWorkspace` loader and `ProbeRuntime` fails safely without throwing into application code.
- SQLite indexing for very large sessions, multi-project enterprise Blazor/ASP.NET Core correlation, distributed OpenTelemetry trace context propagation, and Razor `.razor` generated C# instrumentation are scheduled for Phases 4–5.
