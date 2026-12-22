using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Probe.Core.Json;
using Probe.Runtime;

var jsonMode = args.Contains("--json", StringComparer.OrdinalIgnoreCase);
var results = new List<BenchmarkRow>();

// Warmup JIT
for (var i = 0; i < 50_000; i++)
{
    _ = UninstrumentedWork(i);
}

// 1. Original uninstrumented high-frequency method (1,000,000 calls)
const int hfIterations = 1_000_000;
results.Add(Measure("1. Original (uninstrumented, 1M calls)", hfIterations, () =>
{
    long acc = 0;
    for (var i = 0; i < hfIterations; i++) acc += UninstrumentedWork(i);
    return acc;
}));

// 2. Instrumented — globally disabled (1,000,000 calls)
ProbeRuntime.Configure(new ProbeRuntimeOptions { SessionId = "bench-global-off", Enabled = false });
for (var i = 0; i < 50_000; i++) _ = InstrumentedWork(i, "p-bench-off");
results.Add(Measure("2. Instrumented — globally disabled (1M calls)", hfIterations, () =>
{
    long acc = 0;
    for (var i = 0; i < hfIterations; i++) acc += InstrumentedWork(i, "p-bench-off");
    return acc;
}));

// 3. Instrumented — selectively disabled (recording active, probe muted, 1,000,000 calls)
ProbeRuntime.Configure(new ProbeRuntimeOptions
{
    SessionId = "bench-selective-off",
    Enabled = true,
    InitiallyDisabledProbes = ["p-bench-muted"]
});
for (var i = 0; i < 50_000; i++) _ = InstrumentedWork(i, "p-bench-muted");
results.Add(Measure("3. Instrumented — selectively disabled (1M calls)", hfIterations, () =>
{
    long acc = 0;
    for (var i = 0; i < hfIterations; i++) acc += InstrumentedWork(i, "p-bench-muted");
    return acc;
}));

// 4. Instrumented — enabled, JSONL writer, Activity propagation OFF (100,000 calls)
var tempDir = Path.Combine(Path.GetTempPath(), "probe-bench-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(tempDir);
try
{
    const int enabledIterations = 100_000;
    ProbeRuntime.Configure(new ProbeRuntimeOptions
    {
        SessionId = "bench-enabled-no-act",
        OutputPath = Path.Combine(tempDir, "events-no-act.jsonl"),
        Enabled = true,
        BufferCapacity = 131072,
        EnableActivityPropagation = false
    });
    for (var i = 0; i < 5_000; i++) _ = InstrumentedWork(i, "p-bench-on");
    results.Add(Measure("4. Instrumented — enabled, JSONL, no Activity (100k calls)", enabledIterations, () =>
    {
        long acc = 0;
        for (var i = 0; i < enabledIterations; i++) acc += InstrumentedWork(i, "p-bench-on");
        return acc;
    }));
    var statsNoAct = ProbeRuntime.GetStats();
    ProbeRuntime.FlushAndShutdown();

    // 5. Instrumented — enabled, JSONL writer, W3C Activity propagation ON (100,000 calls)
    ProbeRuntime.Configure(new ProbeRuntimeOptions
    {
        SessionId = "bench-enabled-act",
        OutputPath = Path.Combine(tempDir, "events-act.jsonl"),
        Enabled = true,
        BufferCapacity = 131072,
        EnableActivityPropagation = true
    });
    for (var i = 0; i < 5_000; i++) _ = InstrumentedWork(i, "p-bench-on");
    results.Add(Measure("5. Instrumented — enabled, JSONL + W3C Activity (100k calls)", enabledIterations, () =>
    {
        long acc = 0;
        for (var i = 0; i < enabledIterations; i++) acc += InstrumentedWork(i, "p-bench-on");
        return acc;
    }));
    var statsAct = ProbeRuntime.GetStats();
    ProbeRuntime.FlushAndShutdown();

    // 6. Concurrent operations (64 parallel async workers x 1,000 calls = 64,000 concurrent spans)
    const int workers = 64;
    const int perWorker = 1_000;
    const int totalConcurrent = workers * perWorker;
    ProbeRuntime.Configure(new ProbeRuntimeOptions
    {
        SessionId = "bench-concurrent",
        OutputPath = Path.Combine(tempDir, "events-concurrent.jsonl"),
        Enabled = true,
        BufferCapacity = 131072,
        EnableActivityPropagation = true
    });

    var swConc = Stopwatch.StartNew();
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
    swConc.Stop();
    var statsConc = ProbeRuntime.GetStats();
    ProbeRuntime.FlushAndShutdown();

    results.Add(new BenchmarkRow(
        "6. Concurrent async (64 workers x 1k = 64k spans)",
        totalConcurrent,
        Math.Round(swConc.Elapsed.TotalMilliseconds, 2),
        Math.Round(swConc.Elapsed.TotalNanoseconds / totalConcurrent, 1),
        0,
        statsConc.DroppedEvents));

    var summary = new
    {
        runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
        os = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
        configuration = GetBuildConfig(),
        processorCount = Environment.ProcessorCount,
        results,
        notes = new
        {
            noActivityDropped = statsNoAct.DroppedEvents,
            withActivityDropped = statsAct.DroppedEvents,
            concurrentDropped = statsConc.DroppedEvents
        }
    };

    if (jsonMode)
    {
        Console.WriteLine(JsonSerializer.Serialize(summary, ProbeJson.Pretty));
    }
    else
    {
        Console.WriteLine($"Probe.NET Benchmarks ({summary.configuration}, {summary.runtime}, {summary.processorCount} logical CPUs)");
        Console.WriteLine();
        Console.WriteLine("| Scenario | Calls | Total (ms) | Mean (ns/call) | Alloc (B/call) | Dropped |");
        Console.WriteLine("|---|---:|---:|---:|---:|---:|");
        foreach (var r in results)
        {
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"| {r.Scenario} | {r.Iterations:N0} | {r.TotalMs:F2} | {r.NsPerCall:F1} | {r.BytesPerCall:F1} | {r.DroppedEvents} |"));
        }
    }
}
finally
{
    ProbeRuntime.FlushAndShutdown();
    try { Directory.Delete(tempDir, recursive: true); } catch { }
}

return 0;

static BenchmarkRow Measure(string scenario, int iterations, Func<long> action)
{
    GC.Collect();
    GC.WaitForPendingFinalizers();
    GC.Collect();

    var allocBefore = GC.GetAllocatedBytesForCurrentThread();
    var t0 = Stopwatch.GetTimestamp();
    var sink = action();
    var elapsed = Stopwatch.GetElapsedTime(t0);
    var alloc = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
    GC.KeepAlive(sink);

    return new BenchmarkRow(
        scenario,
        iterations,
        Math.Round(elapsed.TotalMilliseconds, 2),
        Math.Round(elapsed.TotalNanoseconds / iterations, 1),
        Math.Round((double)alloc / iterations, 1),
        0);
}

[MethodImpl(MethodImplOptions.NoInlining)]
static long UninstrumentedWork(int x) => (x * 31L) ^ 0x5A5A;

[MethodImpl(MethodImplOptions.NoInlining)]
static long InstrumentedWork(int x, string probeId)
{
    var scope = ProbeScope.Enter(probeId);
    try
    {
        return (x * 31L) ^ 0x5A5A;
    }
    catch (OperationCanceledException oce) { scope.RecordCanceled(oce); throw; }
    catch (Exception ex) { scope.RecordException(ex); throw; }
    finally { scope.Dispose(); }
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
    int Iterations,
    double TotalMs,
    double NsPerCall,
    double BytesPerCall,
    long DroppedEvents);
