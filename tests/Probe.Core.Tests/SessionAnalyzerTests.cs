using Probe.Analysis;
using Probe.Core.Manifest;
using Probe.Core.Telemetry;
using Xunit;

namespace Probe.Core.Tests;

public sealed class SessionAnalyzerTests
{
    [Fact]
    public void IntervalUnion_ParallelOverlappingChildren_NeverProducesNegativeExclusiveTime()
    {
        // Parent: [0, 100]
        // Child1: [10, 70] (duration 60)
        // Child2: [20, 80] (duration 60)
        // Raw sum of children = 120 > parent 100!
        // Union of children = [10, 80] = 70
        // Exclusive = 100 - 70 = 30
        // Parallel overlap = 120 - 70 = 50
        var result = IntervalUnionCalculator.Compute(
            parentStart: 0,
            parentEnd: 100,
            childIntervals: [(10, 70), (20, 80)]);

        Assert.Equal(70, result.ChildrenUnionTicks);
        Assert.Equal(30, result.ExclusiveTicks);
        Assert.Equal(50, result.ParallelOverlapTicks);
    }

    [Fact]
    public void IntervalUnion_DisjointSequentialChildren_HasZeroOverlap()
    {
        // Parent: [0, 100], Children: [10, 30] and [50, 80] -> union = 50, exclusive = 50, overlap = 0
        var result = IntervalUnionCalculator.Compute(0, 100, [(10, 30), (50, 80)]);
        Assert.Equal(50, result.ChildrenUnionTicks);
        Assert.Equal(50, result.ExclusiveTicks);
        Assert.Equal(0, result.ParallelOverlapTicks);
    }

    [Fact]
    public void Analyze_ComputesCallTreeHotspotsPercentilesAndQuality()
    {
        const long freq = 1_000_000; // 1 tick = 0.001 ms -> 1000 ticks = 1 ms
        var manifest = new ProbeManifest
        {
            Session = "s-test",
            Probes =
            [
                new ProbeMetadata
                {
                    ProbeId = "p-0001",
                    SymbolDisplay = "OrderService.LoadAsync",
                    Signature = "App.OrderService.LoadAsync(int)",
                    Namespace = "App",
                    Type = "App.OrderService",
                    Method = "LoadAsync",
                    RelativeFilePath = "Services/OrderService.cs",
                    StartLine = 25,
                    IsAsync = true,
                    AvailableProbeTypes = ["await", "invocation"]
                },
                new ProbeMetadata
                {
                    ProbeId = "p-0002",
                    SymbolDisplay = "CatalogClient.FetchAsync",
                    Signature = "App.CatalogClient.FetchAsync()",
                    Namespace = "App",
                    Type = "App.CatalogClient",
                    Method = "FetchAsync",
                    RelativeFilePath = "Clients/CatalogClient.cs",
                    StartLine = 10,
                    IsAsync = true,
                    AvailableProbeTypes = ["await"]
                }
            ]
        };

        var baseUtc = DateTime.UtcNow.Ticks;
        var events = new List<ProbeEvent>
        {
            new()
            {
                SessionId = "s-test", ProcessId = 1, TraceId = "t1", SpanId = "s1",
                InvocationId = 1, ParentInvocationId = null, ProbeId = "p-0001",
                StartUtcTicks = baseUtc, StartTimestamp = 0, EndTimestamp = 100_000, TimestampFrequency = freq,
                DurationMs = 100.0, Outcome = ProbeEventOutcome.Completed
            },
            new()
            {
                SessionId = "s-test", ProcessId = 1, TraceId = "t1", SpanId = "s2", ParentSpanId = "s1",
                InvocationId = 2, ParentInvocationId = 1, ProbeId = "p-0002",
                StartUtcTicks = baseUtc + 10 * TimeSpan.TicksPerMillisecond, StartTimestamp = 10_000, EndTimestamp = 70_000, TimestampFrequency = freq,
                DurationMs = 60.0, Outcome = ProbeEventOutcome.Completed
            },
            new()
            {
                SessionId = "s-test", ProcessId = 1, TraceId = "t1", SpanId = "s3", ParentSpanId = "s1",
                InvocationId = 3, ParentInvocationId = 1, ProbeId = "p-0002",
                StartUtcTicks = baseUtc + 20 * TimeSpan.TicksPerMillisecond, StartTimestamp = 20_000, EndTimestamp = 80_000, TimestampFrequency = freq,
                DurationMs = 60.0, Outcome = ProbeEventOutcome.Faulted, ExceptionType = "System.TimeoutException"
            },
            // Orphan event whose parent (999) is missing
            new()
            {
                SessionId = "s-test", ProcessId = 1, TraceId = "t1", SpanId = "s4", ParentSpanId = "missing",
                InvocationId = 4, ParentInvocationId = 999, ProbeId = "p-0002",
                StartUtcTicks = baseUtc + 90 * TimeSpan.TicksPerMillisecond, StartTimestamp = 90_000, EndTimestamp = 95_000, TimestampFrequency = freq,
                DurationMs = 5.0, Outcome = ProbeEventOutcome.Canceled
            }
        };

        var stats = new List<RuntimeProcessStats>
        {
            new() { SessionId = "s-test", ProcessId = 1, TotalRecorded = 6, TotalWritten = 4, DroppedEvents = 2 }
        };

        var analyzer = new SessionAnalyzer();
        var report = analyzer.Analyze(manifest, events, stats);

        Assert.Equal(4, report.EventCount);
        Assert.Equal(2, report.Quality.DroppedEvents);
        Assert.Equal(1, report.Quality.OrphanSpans);

        var parentSymbol = Assert.Single(report.Symbols, s => s.ProbeId == "p-0001");
        Assert.Equal(100.0, parentSymbol.TotalElapsedMs);
        Assert.Equal(30.0, parentSymbol.TotalExclusiveMs); // 100 - union([10,70],[20,80]) = 30
        Assert.Equal(50.0, parentSymbol.TotalParallelOverlapMs); // (60+60) - 70 = 50

        var childSymbol = Assert.Single(report.Symbols, s => s.ProbeId == "p-0002");
        Assert.Equal(3, childSymbol.Calls);
        Assert.Equal(1, childSymbol.ExceptionCount);
        Assert.Equal(1, childSymbol.CancellationCount);

        var md = MarkdownReportExporter.Export(report);
        Assert.Contains("OrderService.LoadAsync", md);
        Assert.Contains("Dropped=2", md);
        Assert.Contains("not CPU time", md);
    }
}
