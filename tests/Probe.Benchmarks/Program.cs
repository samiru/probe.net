using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Probe.Core.Json;
using Probe.Runtime;

var jsonMode = args.Contains("--json", StringComparer.OrdinalIgnoreCase);
var results = new List<BenchmarkRow>();

// Warmup JIT across all paths
for (var i = 0; i < 50_000; i++)
{
    _ = UninstrumentedWork(i);
    _ = TightLoopUninstrumented(100);
}

const int sampleRounds = 15;
const int hfCallsPerRound = 100_000;
const int enabledCallsPerRound = 10_000;
const int tightLoopIters = 10_000;

// 1. Original uninstrumented high-frequency method
results.Add(MeasureSamples("1. Original (uninstrumented)", sampleRounds, hfCallsPerRound, () =>
{
    long acc = 0;
    for (var i = 0; i < hfCallsPerRound; i++) acc += UninstrumentedWork(i);
    return acc;
}));

// 2. Instrumented — globally disabled
ProbeRuntime.Configure(new ProbeRuntimeOptions { SessionId = "bench-global-off", Enabled = false });
for (var i = 0; i < 20_000; i++) _ = InstrumentedWork(i, "p-bench-off");
results.Add(MeasureSamples("2. Instrumented — globally disabled", sampleRounds, hfCallsPerRound, () =>
{
    long acc = 0;
    for (var i = 0; i < hfCallsPerRound; i++) acc += InstrumentedWork(i, "p-bench-off");
    return acc;
}));

// 3. Instrumented — selectively disabled (recording active, probe muted)
ProbeRuntime.Configure(new ProbeRuntimeOptions
{
    SessionId = "bench-selective-off",
    Enabled = true,
    InitiallyDisabledProbes = ["p-bench-muted"]
});
for (var i = 0; i < 20_000; i++) _ = InstrumentedWork(i, "p-bench-muted");
results.Add(MeasureSamples("3. Instrumented — selectively disabled", sampleRounds, hfCallsPerRound, () =>
{
    long acc = 0;
    for (var i = 0; i < hfCallsPerRound; i++) acc += InstrumentedWork(i, "p-bench-muted");
    return acc;
}));

var tempDir = Path.Combine(Path.GetTempPath(), "probe-bench-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(tempDir);
try
{
    // 4. Instrumented — enabled, JSONL writer, no W3C Activity
    ProbeRuntime.Configure(new ProbeRuntimeOptions
    {
        SessionId = "bench-enabled-no-act",
        OutputPath = Path.Combine(tempDir, "events-no-act.jsonl"),
        Enabled = true,
        BufferCapacity = 262144,
        EnableActivityPropagation = false
    });
    for (var i = 0; i < 2_000; i++) _ = InstrumentedWork(i, "p-bench-on");
    var row4 = MeasureSamples("4. Instrumented — enabled, JSONL (no Activity)", sampleRounds, enabledCallsPerRound, () =>
    {
        long acc = 0;
        for (var i = 0; i < enabledCallsPerRound; i++) acc += InstrumentedWork(i, "p-bench-on");
        return acc;
    });
    var statsNoAct = ProbeRuntime.GetStats();
    ProbeRuntime.FlushAndShutdown();
    results.Add(row4 with { DroppedEvents = statsNoAct.DroppedEvents });

    // 5. Instrumented — enabled, JSONL writer + W3C Activity
    ProbeRuntime.Configure(new ProbeRuntimeOptions
    {
        SessionId = "bench-enabled-act",
        OutputPath = Path.Combine(tempDir, "events-act.jsonl"),
        Enabled = true,
        BufferCapacity = 262144,
        EnableActivityPropagation = true
    });
    for (var i = 0; i < 2_000; i++) _ = InstrumentedWork(i, "p-bench-on");
    var row5 = MeasureSamples("5. Instrumented — enabled, JSONL + W3C Activity", sampleRounds, enabledCallsPerRound, () =>
    {
        long acc = 0;
        for (var i = 0; i < enabledCallsPerRound; i++) acc += InstrumentedWork(i, "p-bench-on");
        return acc;
    });
    var statsAct = ProbeRuntime.GetStats();
    ProbeRuntime.FlushAndShutdown();
    results.Add(row5 with { DroppedEvents = statsAct.DroppedEvents });

    // 6. Tight loop comparison: uninstrumented vs aggregated ProbeLoopScope vs per-iteration ProbeScope
    results.Add(MeasureSamples("6a. Tight loop — uninstrumented (10k iters)", sampleRounds, tightLoopIters,
        () => TightLoopUninstrumented(tightLoopIters)));

    ProbeRuntime.Configure(new ProbeRuntimeOptions
    {
        SessionId = "bench-loop-agg",
        OutputPath = Path.Combine(tempDir, "events-loop-agg.jsonl"),
        Enabled = true,
        BufferCapacity = 65536
    });
    _ = TightLoopWithAggregatedLoopProbe(1000, "p-loop-agg");
    var row6b = MeasureSamples("6b. Tight loop — ProbeLoopScope (10k iters -> 1 event)", sampleRounds, tightLoopIters,
        () => TightLoopWithAggregatedLoopProbe(tightLoopIters, "p-loop-agg"));
    var statsLoopAgg = ProbeRuntime.GetStats();
    ProbeRuntime.FlushAndShutdown();
    results.Add(row6b with { DroppedEvents = statsLoopAgg.DroppedEvents });

    ProbeRuntime.Configure(new ProbeRuntimeOptions
    {
        SessionId = "bench-loop-per-iter",
        OutputPath = Path.Combine(tempDir, "events-loop-per-iter.jsonl"),
        Enabled = true,
        BufferCapacity = 262144,
        EnableActivityPropagation = false
    });
    _ = TightLoopWithPerIterationMethodProbe(500, "p-loop-iter");
    var row6c = MeasureSamples("6c. Tight loop — per-iteration ProbeScope (10k events)", sampleRounds, tightLoopIters,
        () => TightLoopWithPerIterationMethodProbe(tightLoopIters, "p-loop-iter"));
    var statsLoopPerIter = ProbeRuntime.GetStats();
    ProbeRuntime.FlushAndShutdown();
    results.Add(row6c with { DroppedEvents = statsLoopPerIter.DroppedEvents });

    // 7. Concurrent async (64 workers x 1,000 = 64,000 concurrent spans)
    const int workers = 64;
    const int perWorker = 1_000;
    const int totalConcurrent = workers * perWorker;
    ProbeRuntime.Configure(new ProbeRuntimeOptions
    {
        SessionId = "bench-concurrent",
        OutputPath = Path.Combine(tempDir, "events-concurrent.jsonl"),
        Enabled = true,
        BufferCapacity = 262144,
        EnableActivityPropagation = true
    });

    var concSamplesNs = new List<double>();
    long totalConcDropped = 0;
    for (var r = 0; r < 5; r++)
    {
        var t0 = Stopwatch.GetTimestamp();
        var tasks = new Task[workers];
        for (var w = 0; w < workers; w++)
        {
            var workerId = w;
            tasks[w] = Task.Run(async () =>
            {
                for (var i = 0; i < perWorker; i++)
                {
                    await InstrumentedAsyncWork(workerId + i, "p-bench-conc").ConfigureAwait(false);
                }
            });
        }
        await Task.WhenAll(tasks);
        var elapsed = Stopwatch.GetElapsedTime(t0);
        concSamplesNs.Add(elapsed.TotalNanoseconds / totalConcurrent);
    }
    totalConcDropped = ProbeRuntime.GetStats().DroppedEvents;
    ProbeRuntime.FlushAndShutdown();

    concSamplesNs.Sort();
    results.Add(new BenchmarkRow(
        "7. Concurrent async (64 workers x 1k = 64k spans)",
        5,
        totalConcurrent,
        Math.Round(Percentile(concSamplesNs, 0.50), 1),
        Math.Round(Percentile(concSamplesNs, 0.95), 1),
        0,
        totalConcDropped));

    var summary = new
    {
        runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
        os = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
        configuration = GetBuildConfig(),
        processorCount = Environment.ProcessorCount,
        results
    };

    if (jsonMode)
    {
        Console.WriteLine(JsonSerializer.Serialize(summary, ProbeJson.Pretty));
    }
    else
    {
        Console.WriteLine($"Probe.NET Benchmarks ({summary.configuration}, {summary.runtime}, {summary.processorCount} logical CPUs)");
        Console.WriteLine();
        Console.WriteLine("| Scenario | Samples | Ops/Sample | Median (ns/op) | P95 (ns/op) | Alloc (B/op) | Dropped |");
        Console.WriteLine("|---|---:|---:|---:|---:|---:|---:|");
        foreach (var r in results)
        {
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"| {r.Scenario} | {r.SampleCount} | {r.OpsPerSample:N0} | {r.MedianNsPerOp:F1} | {r.P95NsPerOp:F1} | {r.BytesPerOp:F1} | {r.DroppedEvents} |"));
        }
    }
}
finally
{
    ProbeRuntime.FlushAndShutdown();
    try { Directory.Delete(tempDir, recursive: true); } catch { }
}

return 0;

static BenchmarkRow MeasureSamples(string scenario, int samples, int opsPerSample, Func<long> action)
{
    var nsPerOpSamples = new List<double>(samples);
    long totalAlloc = 0;

    for (var s = 0; s < samples; s++)
    {
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var t0 = Stopwatch.GetTimestamp();
        var sink = action();
        var elapsed = Stopwatch.GetElapsedTime(t0);
        var alloc = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        GC.KeepAlive(sink);

        nsPerOpSamples.Add(elapsed.TotalNanoseconds / opsPerSample);
        totalAlloc += alloc;
    }

    nsPerOpSamples.Sort();
    return new BenchmarkRow(
        scenario,
        samples,
        opsPerSample,
        Math.Round(Percentile(nsPerOpSamples, 0.50), 1),
        Math.Round(Percentile(nsPerOpSamples, 0.95), 1),
        Math.Round((double)totalAlloc / (samples * (double)opsPerSample), 1),
        0);
}

static double Percentile(IReadOnlyList<double> sorted, double p)
{
    if (sorted.Count == 0) return 0;
    if (sorted.Count == 1) return sorted[0];
    var pos = p * (sorted.Count - 1);
    var lo = (int)Math.Floor(pos);
    var hi = (int)Math.Ceiling(pos);
    return lo == hi ? sorted[lo] : sorted[lo] + (sorted[hi] - sorted[lo]) * (pos - lo);
}

[MethodImpl(MethodImplOptions.NoInlining)]
static long UninstrumentedWork(int x) => (x * 31L) ^ 0x5A5A;

[MethodImpl(MethodImplOptions.NoInlining)]
static long InstrumentedWork(int x, string probeId)
{
    var scope = ProbeScope.Enter(probeId);
    try { return (x * 31L) ^ 0x5A5A; }
    catch (OperationCanceledException oce) { scope.RecordCanceled(oce); throw; }
    catch (Exception ex) { scope.RecordException(ex); throw; }
    finally { scope.Dispose(); }
}

[MethodImpl(MethodImplOptions.NoInlining)]
static long TightLoopUninstrumented(int count)
{
    long acc = 0;
    for (var i = 0; i < count; i++) acc += (i * 31L) ^ 0x5A5A;
    return acc;
}

[MethodImpl(MethodImplOptions.NoInlining)]
static long TightLoopWithAggregatedLoopProbe(int count, string probeId)
{
    long acc = 0;
    var loop = ProbeLoopScope.Enter(probeId);
    try
    {
        for (var i = 0; i < count; i++)
        {
            loop.BeginIteration();
            try { acc += (i * 31L) ^ 0x5A5A; }
            finally { loop.EndIteration(); }
        }
    }
    finally { loop.Dispose(); }
    return acc;
}

[MethodImpl(MethodImplOptions.NoInlining)]
static long TightLoopWithPerIterationMethodProbe(int count, string probeId)
{
    long acc = 0;
    for (var i = 0; i < count; i++)
    {
        acc += InstrumentedWork(i, probeId);
    }
    return acc;
}

[MethodImpl(MethodImplOptions.NoInlining)]
static async Task<long> InstrumentedAsyncWork(int x, string probeId)
{
    var scope = ProbeScope.Enter(probeId);
    try
    {
        if ((x & 15) == 0) await Task.Yield();
        return (x * 31L) ^ 0x5A5A;
    }
    catch (OperationCanceledException oce) { scope.RecordCanceled(oce); throw; }
    catch (Exception ex) { scope.RecordException(ex); throw; }
    finally { scope.Dispose(); }
}

static string GetBuildConfig()
{
#if DEBUG
    return "Debug";
#else
    return "Release";
#endif
}

sealed record BenchmarkRow(
    string Scenario,
    int SampleCount,
    int OpsPerSample,
    double MedianNsPerOp,
    double P95NsPerOp,
    double BytesPerOp,
    long DroppedEvents);
