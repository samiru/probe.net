# Probe.NET Roadmap

## Phase 0 — Technical Feasibility (Complete)
Validate core technical risks with executable code and automated tests:
- [x] Inspect local .NET SDKs, runtimes, targeting packs, and NuGet environment
- [x] Validate `MSBuildLocator` + `MSBuildWorkspace` loading `.sln` / `.csproj` with SDK `11.0.101` and Roslyn `5.0.0`
- [x] Validate `CSharpSyntaxRewriter` method rewriting + in-memory Roslyn compilation verification + `#line` directive mapping
- [x] Validate `AsyncLocal<InvocationFrame>` correlation across nested `async`/`await`, `Task.WhenAll`, `ConfigureAwait(false)`, cancellation, and exceptions
- [x] Validate isolated workspace build with `Probe.Runtime.dll` injection leaving original Git working tree untouched

## Phase 1 — Working Vertical Slice (Complete)
Deliver an end-to-end CLI pipeline producing real measurements from a sample application:
- `Probe.Core`: JSON instrumentation plan, JSON Schema, validator, probe manifest, telemetry DTOs, SHA-256 staleness checksums
- `Probe.Runtime`: `ProbeScope`, `AsyncLocal` frame tracking, bounded channel JSONL writer, dynamic enable/disable registry, fail-safe shutdown
- `Probe.Roslyn`: Solution/project inspector, symbol resolver, plan preview/matcher, `MethodProbeRewriter` (sync + async Task/ValueTask + expression-bodied + unsupported construct reporting)
- `Probe.Build`: Disposable isolated workspace builder, `Probe.Runtime` reference injection, `dotnet build` execution, stale artifact detection
- `Probe.Collector`: Local session store, JSONL reader, instrumented process launcher
- `Probe.Analysis`: Call tree reconstruction, interval-union exclusive elapsed time, percentile stats, hotspot ranking, progressive disclosure report, Markdown/JSON export
- `Probe.Cli`: `inspect`, `symbols`, `plan validate`, `plan preview`, `instrument`, `build`, `run`, `sessions list`, `analyze`, `tree`, `hotspots`, `query`, `export`, `clean`
- `samples/Probe.Sample.Api`: Sample app with deliberate performance bottlenecks (sequential independent awaits, parallel awaits, duplicate service calls, CPU-bound work, repeated LINQ enumeration, exceptions/cancellation)
- Comprehensive automated unit and integration tests comparing original vs. instrumented observable behavior

## Phase 2 — Dynamic Probe Control & Local Collector (Complete)
- [x] Local user-scoped named pipe IPC server/client (`Probe.Collector` <-> `Probe.Runtime`, `PipeOptions.CurrentUserOnly`)
- [x] Multi-process investigation sessions (concurrent instrumented processes streaming into one session)
- [x] Runtime commands: `probe collect serve|start|stop|pause|resume|clear|mark|status|processes`, `probe probes list|enable|disable|reset`
- [x] Scenario boundaries (`markers.jsonl`), chronological `probe timeline`, and baseline diffing (`probe compare`)
- [x] Measured and documented disabled-probe overhead (`25.7 ns/call` global off, `55.0 ns/call` selective off, `0 B` allocated)
- [ ] SQLite optional index for very large sessions (deferred until session sizes warrant indexing)

## Phase 3 — Fine-Grained Instrumentation (Complete)
- [x] Await probes (preserving `ConfigureAwait`, cancellation, exceptions, evaluation order, `ValueTask` single-consumption; explicitly skipping complex embedded awaits)
- [x] Invocation probes (zero closure/delegate allocations; explicitly skipping `out var`/pattern declarations)
- [x] Block and statement probes (Roslyn `AnalyzeDataFlow` scope & `using`-lifetime validation)
- [x] Loop probes (`for`, `foreach`, `while`, `do-while`; single aggregated event with `IterationCount`, total/avg/max duration)
- [x] Branch (`if`/`else if`/`else`/`switch`) and counter probes
- [x] Multi-selector merging per method for iterative drill-down plans

## Phase 4 — Enterprise Application Support (Complete)
- [x] Multi-project solution instrumentation (`samples/Probe.Sample.Enterprise.sln`)
- [x] ASP.NET Core & Blazor Server code-behind lifecycle instrumentation + `BlazorDiagnosticsAnalyzer` (`samples/Probe.Sample.Blazor`)
- [x] Distributed tracing via `System.Diagnostics.Activity`, `ActivitySource("Probe.Runtime")`, W3C `traceparent`, and cross-process trace stitching
- [x] Visual Studio F5 debugging workflow (`probe instrument --vs-profile`, `probe prepare-vs`, `docs/visual-studio.md`)

## Phase 5 — Advanced Diagnostics & Ecosystem (Complete)
- [x] Runtime diagnostics correlation (`System.Runtime` EventListener/EventCounters: CPU, GC, allocations, lock contention, thread pool, exceptions via `--diagnostics`)
- [x] Safe opt-in `value` probes (numeric, boolean, string length, collection count, null check — never enumerates `IEnumerable`)
- [x] Stdio JSON-RPC 2.0 MCP server (`probe mcp`, 14 tools, `docs/mcp.md`)
- [x] Playwright browser-paint correlation (`probe playwright import`, `docs/playwright.md`)
- [x] Release-mode performance benchmark suite (`tests/Probe.Benchmarks`) with published real measured overhead (`docs/benchmarks.md`)
- [x] Razor-generated `.g.cs` & Hot Reload technical feasibility study (`docs/razor-and-hot-reload.md`)
- [ ] Optional SQLite index for very large sessions & inline `.razor` `@code` block rewriting (future enhancements)
