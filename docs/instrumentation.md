# Instrumentation Model & Roslyn Rewriting

## Declarative Instrumentation Plan

Plans conform to [schemas/instrumentation-plan.schema.json](../schemas/instrumentation-plan.schema.json).

### Supported Selectors
Each entry in `targets` supports combining (logical AND):
- `project`, `assembly`, `namespace`, `type`, `method`, `signature`, `file` (supports `*`, `**`, `?` globs)
- `lines`: `{ "start": <1-based>, "end": <1-based> }`
- `nodeKind`: e.g. `"MethodDeclaration"`
- `probeId`: optional explicit stable probe ID
- `probes`: list of probe kinds:
  - **Implemented (Phases 1–3)**: `method`, `await`, `invocation`, `loop`, `branch`, `block`, `statement`, `counter`
  - **Scheduled (Phase 5)**: `value`

Multiple selectors matching the same method are merged cleanly — for example, a broad `method` selector over an entire namespace combined with targeted `await`/`loop`/`invocation` selectors on hot methods or line ranges.

### Exclude Rules
Global `exclude` globs (e.g., `["*.Tests", "*.Designer.cs"]`) filter out projects, assemblies, relative file paths, filenames, and full type names before matching.

## Probe Transformations (`CompositeProbeRewriter`)

All transformations use `CSharpSyntaxRewriter` + `SemanticModel` with **zero delegate/closure allocations** and **zero extra async state machines**, followed by in-memory Roslyn compilation verification before emitting files to the isolated workspace.

### Method Probe (`"method"`)
Wraps eligible sync and `async` (`Task`, `Task<T>`, `ValueTask`, `ValueTask<T>`) block- and expression-bodied methods in a `struct` `ProbeScope` with `try / catch (OperationCanceledException) / catch (Exception) / finally` using bare `throw;` and `#line hidden` / `#line <line> "<file>"` directives. Existing `#if`/`#else`/`#endif` trivia on closing braces is preserved.

### Await Probe (`"await"`)
Instruments individual `await` statements (`await expr;`, `var x = await expr;`, `x = await expr;`, `return await expr;`) without touching `ConfigureAwait`, cancellation, evaluation order, synchronization context, or `ValueTask` single-consumption rules. For `var x = await expr;`, declares `<ExplicitType> x;` in the outer block scope and wraps `x = await expr;`. Complex embedded awaits (`if (await ...)`, `await using`, anonymous-type locals) are explicitly skipped (`ComplexAwaitContext`).

### Invocation Probe (`"invocation"`)
Wraps selected synchronous/non-awaited invocation statements (`foo();`, `var x = foo();`, `x = foo();`, `return foo();`) in `ProbeScope.Enter(..., "invocation")`. Statements declaring `out var` or pattern variables are explicitly skipped (`DeclaresOutOrPatternVariable`) so outer variable scope is never broken.

### Loop Probe (`"loop"`)
Supports `for`, `foreach`, `while`, and `do-while`. Uses stack-allocated `ProbeLoopScope` (`BeginIteration` / `EndIteration` in `try/finally` preserving `continue`, `break`, `return`, and exceptions) to emit **one aggregated event per loop execution** containing total elapsed time, `iterationCount`, `avgIterationMs`, and `maxIterationMs` — preventing per-iteration event storms.

### Branch Probe (`"branch"`)
Inserts lightweight `ProbeScope.RecordBranchHit(probeId)` markers into `if`, `else if`, `else`, and `switch` case sections to measure exact branch execution counts without altering control flow.

### Block & Statement Probes (`"block"`, `"statement"`)
- **`block`**: Wraps a contiguous statement slice matching `lines` (or nested explicit `{ ... }` blocks) after validating variable lifetimes with Roslyn `SemanticModel.AnalyzeDataFlow`. Slices with escaping locals (`BlockVariableEscapesScope`), shortened `using var` lifetimes (`BlockUsingLifetime`), or `goto`/labels are explicitly skipped.
- **`statement`**: Instruments targeted statements explicitly (never all statements by default), skipping jumps, labels, `using` declarations, and `out var` declarations.

### Counter Probe (`"counter"`)
Inserts `ProbeScope.RecordCounter(probeId)` at method entry (or before line-range matched statements) to record explicit execution counters.

### Explicitly Skipped Constructs
Unsupported constructs are never rewritten silently; they appear in `manifest.skipped` with a `reasonCode`:
- Method-level: `NoBody`, `AlreadyInstrumented`, `AsyncVoid`, `Iterator`, `AsyncIterator`, `RefReturn`, `RefStruct`, `UnsafeCode`, `GotoControlFlow`, `CompilerGenerated`, `NonAsyncTaskPassThrough`, `NonAsyncValueTaskPassThrough`
- Fine-grained: `ComplexAwaitContext`, `DeclaresOutOrPatternVariable`, `UnsupportedLocalVariableType`, `BlockVariableEscapesScope`, `BlockUsingLifetime`, `BlockGotoControlFlow`, `LoopGotoControlFlow`, `ExpressionBodiedFineGrainedUnsupported`

## Measured Overhead of Disabled Probes

When a broad set of probes is compiled into a development build and selectively toggled at runtime via `probe probes disable` or `probe collect pause`, `ProbeScope.Enter` exits early with a `default(ProbeScope)` value type without touching `Stopwatch`, `AsyncLocal`, or the telemetry channel.

Measured on Windows 11 (`win-x64`, .NET `10.0.16`, Debug build, 200,000 warmed iterations via `ProbeRuntimeTests.DisabledProbeOverhead_ZeroAllocationsAndLowLatency`):

| Mode | Observed Time per Call | Managed Heap Allocations |
|---|---:|---:|
| Globally disabled (`recording = false`) | **25.7 ns/call** | **0 bytes** |
| Selectively disabled (recording active, probe muted via override map) | **55.0 ns/call** | **0 bytes** |

Note: Release-mode JIT builds reduce these numbers further; full high-frequency & concurrent `BenchmarkDotNet` suites are scheduled for Phase 5 (`tests/Probe.Benchmarks`).
