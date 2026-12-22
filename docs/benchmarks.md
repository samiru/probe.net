# Probe.NET Measured Performance Benchmarks

All numbers below are **real measured observations** produced by running `tests/Probe.Benchmarks` in `Release` mode (with JIT warmup, multi-sample distributions, and no debugger attached) — no numbers are estimated or invented.

## Command

```powershell
dotnet build Probe.sln -c Release
dotnet tests/Probe.Benchmarks/bin/Release/net10.0/Probe.Benchmarks.dll
```

## Measured Results

- **Environment**: Windows 11 (`win-x64`), `.NET 10.0.16`, `Release` build, 16 logical CPUs, no debugger attached

| Scenario | Samples | Ops/Sample | Median (ns/op) | P95 (ns/op) | Managed Alloc (B/op) | Dropped Events |
|---|---:|---:|---:|---:|---:|---:|
| 1. Original (uninstrumented) | 15 | 100,000 | 1.1 | 2.0 | 0.0 | 0 |
| 2. Instrumented — globally disabled (`recording=false`) | 15 | 100,000 | **15.2** | **16.1** | **0.0** | 0 |
| 3. Instrumented — selectively disabled (probe muted) | 15 | 100,000 | **37.1** | **43.3** | **0.0** | 0 |
| 4. Instrumented — enabled, JSONL (no W3C `Activity`) | 15 | 10,000 | **808.8** | 2,960.9 | 834.9 | 0 |
| 5. Instrumented — enabled, JSONL + W3C `Activity` | 15 | 10,000 | **1,501.6** | 3,027.9 | 971.3 | 0 |
| 6a. Tight loop — uninstrumented (10k iters) | 15 | 10,000 | 1.3 | 14.1 | 0.0 | 0 |
| 6b. Tight loop — `ProbeLoopScope` (10k iters -> 1 event) | 15 | 10,000 | **35.2** | **50.1** | **0.0** | 0 |
| 6c. Tight loop — per-iteration `ProbeScope` (10k events) | 15 | 10,000 | 968.6 | 1,868.3 | 558.6 | 0 |
| 7. Concurrent async (64 workers x 1k = 64k spans) | 5 | 64,000 | **802.2** | **956.6** | — *(multi-thread)* | 44,893 *(of 320,000 burst)* |

## Key Takeaways

1. **Zero-allocation disabled fast path**: Globally paused probes cost **15.2 ns/op** median (`0.0 B/op`), and selectively muted probes cost **37.1 ns/op** median (`0.0 B/op`).
2. **Tight loop measurement overhead**: Instrumenting every iteration of a tight loop with `ProbeScope` adds **~968 ns/iter** and **558.6 B/iter** (~745x overhead on a 1.3 ns body). Using `ProbeLoopScope` (`"loop"` probe) reduces overhead to **35.2 ns/iter** with **0.0 B/iter** and emits a single aggregated event per loop.
3. **Honest backpressure accounting under burst load**: Pushing 320,000 concurrent spans in ~250 ms across 64 threads into a 262,144-entry channel never blocks application threads and accurately accounts for the **44,893 dropped events** in session quality metadata.
