# Known Limitations & Scope Boundaries (Phase 1)

## Instrumentation Coverage
- Phase 1 implements **method probes** only. Fine-grained probes (`await`, `invocation`, `block`, `statement`, `loop`, `branch`, `counter`, `value`) are validated in the plan schema and reported as `availableProbeTypes` in analysis, with rewriting scheduled for Phase 3.
- Non-async pass-through methods returning `Task`/`Task<T>` or `ValueTask`/`ValueTask<T>` are explicitly skipped (`NonAsyncTaskPassThrough` / `NonAsyncValueTaskPassThrough`) rather than reporting misleading synchronous-handoff durations or risking double consumption of a `ValueTask`.
- Unsupported language constructs (`yield` iterators, `IAsyncEnumerable`, `ref` returns, `ref struct` methods/signatures, `unsafe` code, `async void`, `goto`, compiler-generated methods, bodyless abstract/extern/partial declarations) are explicitly skipped and reported in the manifest.

## Telemetry & Metrics
- Measurements represent **observed wall-clock elapsed time** (`Stopwatch.GetTimestamp()`), NOT CPU time or thread execution time.
- Exclusive/unexplained elapsed time is calculated using the **union of direct child intervals** clamped to the parent interval. Uninstrumented child work, synchronous CPU work, thread-pool queuing, and async suspension all appear in `unexplainedElapsedMs` until instrumented further or correlated with EventPipe (Phase 5).
- By default, argument values, return values, HTTP bodies/headers, SQL parameters, connection strings, and exception messages are **never captured**. Only exception type full names are recorded when `captureExceptions` is enabled.

## Environment & Tooling
- Roslyn `5.0.0` `MSBuildWorkspace` communicates with its out-of-process `BuildHost` over Windows Named Pipes. In locked-down AppContainer sandboxes where named pipe connections are denied (`UnauthorizedAccessException`), `MsBuildWorkspaceLoader` automatically falls back to a direct `AdhocWorkspace` `.sln`/`.csproj` loader and records a diagnostic notice.
- Dynamic runtime probe activation over local IPC (`probe probes enable/disable` against an already-running process) is scheduled for Phase 2 (the in-process toggle registry is already built into `Probe.Runtime`).
- Razor `.razor` generated C# code and Blazor code-behind workflows are scheduled for Phases 4–5.
