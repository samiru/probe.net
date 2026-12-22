# Instrumentation Model & Roslyn Rewriting

## Declarative Instrumentation Plan

Plans conform to [schemas/instrumentation-plan.schema.json](../schemas/instrumentation-plan.schema.json).

### Supported Selectors
Each entry in `targets` supports combining (logical AND):
- `project`, `assembly`, `namespace`, `type`, `method`, `signature`, `file` (supports `*`, `**`, `?` globs)
- `lines`: `{ "start": <1-based>, "end": <1-based> }`
- `nodeKind`: e.g. `"MethodDeclaration"`
- `probeId`: optional explicit stable probe ID
- `probes`: list of probe kinds (`"method"` implemented in Phase 1; `"await"`, `"invocation"`, `"block"`, `"statement"`, `"loop"`, `"branch"`, `"counter"`, `"value"` reserved for Phase 3+)

### Exclude Rules
Global `exclude` globs (e.g., `["*.Tests", "*.Designer.cs"]`) filter out projects, assemblies, relative file paths, filenames, and full type names before matching.

## Phase 1 Method Transformation

Eligible synchronous and `async` (`Task`, `Task<T>`, `ValueTask`, `ValueTask<T>`) methods—both block-bodied and expression-bodied—are rewritten to:

```csharp
#line hidden
    var __probe_scope = global::Probe.Runtime.ProbeScope.Enter("p-0001");
    try
    {
#line 42 "C:\\path\\to\\OriginalFile.cs"
        // original method body statements (with original #if/#else/#endif trivia preserved)
#line hidden
    }
    catch (global::System.OperationCanceledException __probe_oce)
    {
        __probe_scope.RecordCanceled(__probe_oce);
        throw;
    }
    catch (global::System.Exception __probe_ex)
    {
        __probe_scope.RecordException(__probe_ex);
        throw;
    }
    finally
    {
        __probe_scope.Dispose();
    }
#line 55 "C:\\path\\to\\OriginalFile.cs"
```

### Properties Preserved
- Public method signatures, modifiers, attributes, generic constraints, and return types remain untouched.
- Zero extra async state machines or closure allocations.
- `ProbeScope` is a `struct` (zero heap allocation when disabled).
- Bare `throw;` preserves original exception instances and CLR stack traces.
- Local `using var` declarations keep identical block lifetime inside `try { ... }`.
- `#line hidden` and `#line <originalLine> "<originalFile>"` preserve source mapping and Visual Studio stepping.
- Existing `#if` / `#else` / `#endif` conditional compilation trivia on closing braces is preserved.
- Rewritten syntax trees are verified in-memory with Roslyn before emitting files to the isolated workspace.

### Explicitly Skipped Constructs
Unsupported constructs are never rewritten silently; they appear in `manifest.skipped` with a `reasonCode`:
- `NoBody` (abstract, extern, interface, partial declaration without body)
- `AlreadyInstrumented` (prevents duplicate instrumentation)
- `AsyncVoid`
- `Iterator` (`yield return` / `yield break`)
- `AsyncIterator` (`IAsyncEnumerable<T>` / `IAsyncEnumerator<T>`)
- `RefReturn` (`ref` / `ref readonly` returns)
- `RefStruct` (methods on or taking/returning `ref struct` types)
- `UnsafeCode` (`unsafe` methods/types/blocks or pointer signatures)
- `GotoControlFlow`
- `CompilerGenerated`
- `NonAsyncTaskPassThrough` / `NonAsyncValueTaskPassThrough`

## Measured Overhead of Disabled Probes

When a broad set of probes is compiled into a development build and selectively toggled at runtime via `probe probes disable` or `probe collect pause`, `ProbeScope.Enter` exits early with a `default(ProbeScope)` value type without touching `Stopwatch`, `AsyncLocal`, or the telemetry channel.

Measured on Windows 11 (`win-x64`, .NET `10.0.16`, Debug build, 200,000 warmed iterations via `ProbeRuntimeTests.DisabledProbeOverhead_ZeroAllocationsAndLowLatency`):

| Mode | Observed Time per Call | Managed Heap Allocations |
|---|---:|---:|
| Globally disabled (`recording = false`) | **25.7 ns/call** | **0 bytes** |
| Selectively disabled (recording active, probe muted via override map) | **55.0 ns/call** | **0 bytes** |

Note: Release-mode JIT builds reduce these numbers further; full high-frequency & concurrent `BenchmarkDotNet` suites are scheduled for Phase 5 (`tests/Probe.Benchmarks`).
