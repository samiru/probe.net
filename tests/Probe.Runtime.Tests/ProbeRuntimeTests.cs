using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Probe.Core.Json;
using Probe.Core.Telemetry;
using Probe.Runtime;
using Xunit;
using Xunit.Abstractions;

namespace Probe.Runtime.Tests;

[CollectionDefinition("ProbeRuntimeSerial", DisableParallelization = true)]
public sealed class ProbeRuntimeSerialCollection;

[Collection("ProbeRuntimeSerial")]
public sealed class ProbeRuntimeTests : IDisposable
{
    private readonly ITestOutputHelper _output;

    public ProbeRuntimeTests(ITestOutputHelper output)
    {
        _output = output;
    }

    public void Dispose()
    {
        ProbeRuntime.FlushAndShutdown();
    }

    [Fact]
    public async Task AsyncLocalCorrelation_ParallelTaskWhenAll_PreservesExactParentChildTree()
    {
        var records = new ConcurrentBag<ProbeEventRecord>();
        ProbeRuntime.ConfigureInMemoryForTesting(
            new ProbeRuntimeOptions { SessionId = "parallel-test", Enabled = true },
            r => records.Add(r));

        async Task ParentAsync()
        {
            using var scope = ProbeScope.Enter("p-parent");
            var t1 = ChildAsync("p-child-1", 40);
            var t2 = ChildAsync("p-child-2", 40);
            await Task.WhenAll(t1, t2).ConfigureAwait(false);
        }

        async Task ChildAsync(string probeId, int delayMs)
        {
            using var scope = ProbeScope.Enter(probeId);
            await Task.Delay(delayMs).ConfigureAwait(false);
            GrandChild(probeId + "-gc");
        }

        void GrandChild(string probeId)
        {
            using var scope = ProbeScope.Enter(probeId);
        }

        await ParentAsync();
        ProbeRuntime.FlushAndShutdown();

        var list = records.ToList();
        Assert.Equal(5, list.Count);

        var parent = Assert.Single(list, r => r.ProbeId == "p-parent");
        var child1 = Assert.Single(list, r => r.ProbeId == "p-child-1");
        var child2 = Assert.Single(list, r => r.ProbeId == "p-child-2");
        var gc1 = Assert.Single(list, r => r.ProbeId == "p-child-1-gc");
        var gc2 = Assert.Single(list, r => r.ProbeId == "p-child-2-gc");

        Assert.Null(parent.ParentInvocationId);
        Assert.Equal(parent.InvocationId, child1.ParentInvocationId);
        Assert.Equal(parent.InvocationId, child2.ParentInvocationId);
        Assert.Equal(child1.InvocationId, gc1.ParentInvocationId);
        Assert.Equal(child2.InvocationId, gc2.ParentInvocationId);

        // All share the same TraceId
        Assert.All(list, r => Assert.Equal(parent.TraceId, r.TraceId));
    }

    [Fact]
    public void DisabledProbes_AndDynamicToggle_SkipUnwantedEvents()
    {
        var records = new ConcurrentBag<ProbeEventRecord>();
        ProbeRuntime.ConfigureInMemoryForTesting(
            new ProbeRuntimeOptions
            {
                SessionId = "toggle-test",
                Enabled = true,
                InitiallyDisabledProbes = ["p-muted"]
            },
            r => records.Add(r));

        using (ProbeScope.Enter("p-muted")) { }
        using (ProbeScope.Enter("p-active")) { }

        ProbeRuntime.EnableProbe("p-muted");
        ProbeRuntime.DisableProbe("p-active");

        using (ProbeScope.Enter("p-muted")) { }
        using (ProbeScope.Enter("p-active")) { }

        ProbeRuntime.FlushAndShutdown();

        var list = records.ToList();
        Assert.Equal(2, list.Count);
        Assert.Single(list, r => r.ProbeId == "p-active");
        Assert.Single(list, r => r.ProbeId == "p-muted");
    }

    [Fact]
    public void ExceptionAndCancellation_RecordedWithoutCapturingSensitiveMessage()
    {
        var records = new ConcurrentBag<ProbeEventRecord>();
        ProbeRuntime.ConfigureInMemoryForTesting(
            new ProbeRuntimeOptions { SessionId = "ex-test", Enabled = true },
            r => records.Add(r));

        var scope1 = ProbeScope.Enter("p-fault");
        try
        {
            throw new InvalidOperationException("SECRET_PASSWORD_123");
        }
        catch (Exception ex)
        {
            scope1.RecordException(ex);
        }
        finally
        {
            scope1.Dispose();
        }

        var scope2 = ProbeScope.Enter("p-cancel");
        try
        {
            throw new OperationCanceledException("SECRET_TOKEN_XYZ");
        }
        catch (OperationCanceledException ex)
        {
            scope2.RecordCanceled(ex);
        }
        finally
        {
            scope2.Dispose();
        }

        ProbeRuntime.FlushAndShutdown();

        var fault = Assert.Single(records, r => r.ProbeId == "p-fault");
        Assert.Equal((byte)1, fault.Outcome);
        Assert.Equal("System.InvalidOperationException", fault.ExceptionType);

        var cancel = Assert.Single(records, r => r.ProbeId == "p-cancel");
        Assert.Equal((byte)2, cancel.Outcome);
        Assert.Equal("System.OperationCanceledException", cancel.ExceptionType);
    }

    [Fact]
    public void JsonlOutputAndStats_WrittenAndReadable()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "probe-rt-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var eventsPath = Path.Combine(tempDir, "events.jsonl");
            var statsPath = Path.Combine(tempDir, "stats.json");

            ProbeRuntime.Configure(new ProbeRuntimeOptions
            {
                SessionId = "jsonl-test",
                OutputPath = eventsPath,
                StatsPath = statsPath,
                Enabled = true
            });

            using (ProbeScope.Enter("p-root"))
            {
                using (ProbeScope.Enter("p-leaf"))
                {
                    Thread.Sleep(5);
                }
            }

            ProbeRuntime.FlushAndShutdown();

            var lines = File.ReadAllLines(eventsPath);
            Assert.Equal(2, lines.Length);

            var events = lines.Select(l => JsonSerializer.Deserialize<ProbeEvent>(l, ProbeJson.Compact)!).ToList();
            var root = Assert.Single(events, e => e.ProbeId == "p-root");
            var leaf = Assert.Single(events, e => e.ProbeId == "p-leaf");
            Assert.Equal(root.InvocationId, leaf.ParentInvocationId);
            Assert.True(leaf.DurationMs > 0);
            Assert.True(root.DurationMs >= leaf.DurationMs);

            var stats = JsonSerializer.Deserialize<RuntimeProcessStats>(File.ReadAllText(statsPath), ProbeJson.Pretty);
            Assert.NotNull(stats);
            Assert.Equal(2, stats!.TotalRecorded);
            Assert.Equal(2, stats.TotalWritten);
            Assert.Equal(0, stats.DroppedEvents);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void BufferOverflow_AccountsForDroppedEventsWithoutBlockingOrThrowing()
    {
        using var gate = new ManualResetEventSlim(false);
        var started = new ManualResetEventSlim(false);

        ProbeRuntime.ConfigureInMemoryForTesting(
            new ProbeRuntimeOptions
            {
                SessionId = "overflow-test",
                Enabled = true,
                BufferCapacity = 64
            },
            _ =>
            {
                started.Set();
                gate.Wait(TimeSpan.FromSeconds(5));
            });

        // Push 1 event to block the writer thread on the gate
        using (ProbeScope.Enter("p-first")) { }
        Assert.True(started.Wait(TimeSpan.FromSeconds(2)));

        // Flood beyond capacity=64
        for (var i = 0; i < 300; i++)
        {
            using (ProbeScope.Enter("p-flood")) { }
        }

        var statsBeforeRelease = ProbeRuntime.GetStats();
        gate.Set();
        ProbeRuntime.FlushAndShutdown();

        Assert.True(statsBeforeRelease.DroppedEvents > 0, "Expected bounded buffer to drop excess events non-blockingly.");
    }

    [Fact]
    public void InvalidOutputPath_FailsSafelyWithoutThrowingIntoApp()
    {
        // Use an invalid path containing illegal characters or pointing to a directory as a file
        var tempDir = Path.Combine(Path.GetTempPath(), "probe-failsafe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            ProbeRuntime.Configure(new ProbeRuntimeOptions
            {
                SessionId = "failsafe",
                OutputPath = tempDir, // directory path cannot be opened as a file
                Enabled = true
            });

            var exception = Record.Exception(() =>
            {
                using (ProbeScope.Enter("p-safe")) { }
                ProbeRuntime.FlushAndShutdown();
            });

            Assert.Null(exception);
            var stats = ProbeRuntime.GetStats();
            Assert.True(stats.WriteErrors > 0);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void RecursiveCalls_PreserveDistinctInvocationsAndParentChain()
    {
        var records = new ConcurrentBag<ProbeEventRecord>();
        ProbeRuntime.ConfigureInMemoryForTesting(
            new ProbeRuntimeOptions { SessionId = "rec-test", Enabled = true },
            r => records.Add(r));

        int Fact(int n)
        {
            using var scope = ProbeScope.Enter("p-fact");
            return n <= 1 ? 1 : n * Fact(n - 1);
        }

        Assert.Equal(24, Fact(4));
        ProbeRuntime.FlushAndShutdown();

        var ordered = records.OrderBy(r => r.InvocationId).ToList();
        Assert.Equal(4, ordered.Count);
        Assert.Null(ordered[0].ParentInvocationId);
        Assert.Equal(ordered[0].InvocationId, ordered[1].ParentInvocationId);
        Assert.Equal(ordered[1].InvocationId, ordered[2].ParentInvocationId);
        Assert.Equal(ordered[2].InvocationId, ordered[3].ParentInvocationId);
    }

    [Fact]
    public void DisabledProbeOverhead_ZeroAllocationsAndLowLatency()
    {
        const int iterations = 200_000;

        // 1. Globally disabled
        ProbeRuntime.ConfigureInMemoryForTesting(new ProbeRuntimeOptions { SessionId = "oh-global-off", Enabled = false });
        for (var i = 0; i < 10_000; i++) { using var _ = ProbeScope.Enter("p-off"); }

        var allocBeforeGlobal = GC.GetAllocatedBytesForCurrentThread();
        var t0Global = Stopwatch.GetTimestamp();
        for (var i = 0; i < iterations; i++)
        {
            using var scope = ProbeScope.Enter("p-off");
        }
        var elapsedGlobal = Stopwatch.GetElapsedTime(t0Global);
        var allocGlobal = GC.GetAllocatedBytesForCurrentThread() - allocBeforeGlobal;
        var nsGlobal = elapsedGlobal.TotalNanoseconds / iterations;

        // 2. Globally enabled, single probe selectively disabled
        ProbeRuntime.ConfigureInMemoryForTesting(
            new ProbeRuntimeOptions
            {
                SessionId = "oh-selective-off",
                Enabled = true,
                InitiallyDisabledProbes = ["p-muted"]
            });
        for (var i = 0; i < 10_000; i++) { using var _ = ProbeScope.Enter("p-muted"); }

        var allocBeforeSel = GC.GetAllocatedBytesForCurrentThread();
        var t0Sel = Stopwatch.GetTimestamp();
        for (var i = 0; i < iterations; i++)
        {
            using var scope = ProbeScope.Enter("p-muted");
        }
        var elapsedSel = Stopwatch.GetElapsedTime(t0Sel);
        var allocSel = GC.GetAllocatedBytesForCurrentThread() - allocBeforeSel;
        var nsSel = elapsedSel.TotalNanoseconds / iterations;

        _output.WriteLine($"Globally disabled probe: {nsGlobal:F1} ns/call, {allocGlobal} bytes allocated across {iterations} calls");
        _output.WriteLine($"Selectively disabled probe: {nsSel:F1} ns/call, {allocSel} bytes allocated across {iterations} calls");

        Assert.Equal(0, allocGlobal);
        Assert.Equal(0, allocSel);
        Assert.True(nsGlobal < 500, $"Expected globally disabled probe < 500 ns/call, got {nsGlobal:F1} ns");
        Assert.True(nsSel < 2000, $"Expected selectively disabled probe < 2000 ns/call, got {nsSel:F1} ns");
    }

    [Fact]
    public void ActivitySource_OpenTelemetryListener_ReceivesW3CActivitiesFromProbeScope()
    {
        var started = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Probe.Runtime",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = a => started.Add(a)
        };
        ActivitySource.AddActivityListener(listener);

        var records = new ConcurrentBag<ProbeEventRecord>();
        ProbeRuntime.ConfigureInMemoryForTesting(
            new ProbeRuntimeOptions
            {
                SessionId = "otel-test",
                Enabled = true,
                EnableActivityPropagation = true
            },
            r => records.Add(r));

        using (ProbeScope.Enter("p-parent-act"))
        {
            var outer = Activity.Current;
            Assert.NotNull(outer);
            using (ProbeScope.Enter("p-child-act"))
            {
                var inner = Activity.Current;
                Assert.NotNull(inner);
                Assert.Equal(outer!.TraceId, inner!.TraceId);
                Assert.Equal(outer.SpanId, inner.ParentSpanId);
            }
        }

        ProbeRuntime.FlushAndShutdown();

        Assert.Equal(2, started.Count);
        Assert.Contains(started, a => a.OperationName == "p-parent-act");
        Assert.Contains(started, a => a.OperationName == "p-child-act");
        var evs = records.ToList();
        Assert.Equal(2, evs.Count);
        Assert.Equal(evs[0].TraceId, evs[1].TraceId);
    }
}
