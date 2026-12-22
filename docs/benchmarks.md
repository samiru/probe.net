# Probe.NET Measured Performance Benchmarks

All numbers below are **real measured observations** produced by running `tests/Probe.Benchmarks` in `Release` mode — no numbers are estimated or invented.

## Command

```powershell
dotnet run -c Release --project tests/Probe.Benchmarks
```

## Measured Results

- **Environment**: Windows 11 (`win-x64`), `.NET 10.0.16`, `Release` build, 16 logical CPUs
- **Target method**: `[MethodImpl(MethodImplOptions.NoInlining)] static long Work(int x) => (x * 31L) ^ 0x5A5A;`

| Scenario | Calls | Total (ms) | Mean (ns/call) | Managed Alloc (B/call) | Dropped Events |
|---|---:|---:|---:|---:|---:|
| 1. Original (uninstrumented) | 1,000,000 | 1.28 | 1.3 | 0.0 | 0 |
| 2. Instrumented — globally disabled (`recording=false`) | 1,000,000 | 15.19 | **15.2** | **0.0** | 0 |
| 3. Instrumented — selectively disabled (probe muted) | 1,000,000 | 36.94 | **36.9** | **0.0** | 0 |
| 4. Instrumented — enabled, JSONL writer, no W3C `Activity` | 100,000 | 103.69 | **1,036.9** | 673.2 | 0 |
| 5. Instrumented — enabled, JSONL writer + W3C `Activity` | 100,000 | 154.53 | **1,545.3** | 1,089.3 | 0 |
| 6. Concurrent async (64 workers x 1,000 spans) | 64,000 | 70.36 | **1,099.3** | — *(multi-thread)* | 0 |

## Key Takeaways

1. **Zero-allocation disabled fast path**: Compiling a wide set of probes into a development build and keeping them muted costs **15.2 ns/call** (globally paused) or **36.9 ns/call** (selectively muted) with **0 bytes allocated** — enabling zero-restart iterative investigation via `probe probes enable/disable`.
2. **Low enabled overhead (~1.0–1.5 µs/call)**: Enabled instrumentation handles ~910k concurrent spans/sec across 64 async workers with **0 dropped events** on a 131,072-entry bounded channel.
3. **Selective instrumentation matters**: Instrumenting tight inner loops directly as method/statement calls on millions of iterations would add ~1 µs per call; use **`loop` probes** (`ProbeLoopScope`) instead, which aggregate the entire loop into **1 telemetry event** on loop exit.
