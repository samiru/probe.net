using Probe.Analysis;
using Probe.Core.Collector;
using Probe.Core.Manifest;
using Probe.Core.Telemetry;
using Xunit;

namespace Probe.Core.Tests;

public sealed class TimelineAndCompareTests
{
    [Fact]
    public void BuildTimeline_InterleavesSpansAndMarkersChronologically()
    {
        const long freq = 1_000_000;
        var t0 = new DateTime(2026, 12, 22, 10, 0, 0, DateTimeKind.Utc).Ticks;

        var manifest = new ProbeManifest
        {
            Session = "timeline-test",
            Probes =
            [
                new ProbeMetadata { ProbeId = "p-1", SymbolDisplay = "Svc.StepA", Signature = "App.Svc.StepA()", RelativeFilePath = "Svc.cs", StartLine = 10 },
                new ProbeMetadata { ProbeId = "p-2", SymbolDisplay = "Svc.StepB", Signature = "App.Svc.StepB()", RelativeFilePath = "Svc.cs", StartLine = 20 }
            ]
        };

        var events = new List<ProbeEvent>
        {
            new()
            {
                SessionId = "timeline-test", ProcessId = 100, InvocationId = 1, ProbeId = "p-1",
                StartUtcTicks = t0 + 10 * TimeSpan.TicksPerMillisecond, StartTimestamp = 10_000, EndTimestamp = 35_000,
                TimestampFrequency = freq, DurationMs = 25.0
            },
            new()
            {
                SessionId = "timeline-test", ProcessId = 100, InvocationId = 2, ProbeId = "p-2",
                StartUtcTicks = t0 + 50 * TimeSpan.TicksPerMillisecond, StartTimestamp = 50_000, EndTimestamp = 90_000,
                TimestampFrequency = freq, DurationMs = 40.0
            }
        };

        var markers = new List<ScenarioMarker>
        {
            new() { MarkerId = "m-0001", SessionId = "timeline-test", Name = "Click Load", Phase = "start", TimestampUtcTicks = t0 },
            new() { MarkerId = "m-0002", SessionId = "timeline-test", Name = "Midpoint", Phase = "point", TimestampUtcTicks = t0 + 40 * TimeSpan.TicksPerMillisecond }
        };

        var timeline = TimelineAndComparisonEngine.BuildTimeline(manifest, events, [], markers);

        Assert.Equal(4, timeline.EntryCount);
        Assert.Equal("marker", timeline.Entries[0].Kind);
        Assert.Equal("Click Load", timeline.Entries[0].MarkerName);
        Assert.Equal(0.0, timeline.Entries[0].StartOffsetMs);

        Assert.Equal("span", timeline.Entries[1].Kind);
        Assert.Equal("Svc.StepA", timeline.Entries[1].Symbol);
        Assert.Equal(10.0, timeline.Entries[1].StartOffsetMs);

        Assert.Equal("marker", timeline.Entries[2].Kind);
        Assert.Equal("Midpoint", timeline.Entries[2].MarkerName);
        Assert.Equal(40.0, timeline.Entries[2].StartOffsetMs);

        Assert.Equal("span", timeline.Entries[3].Kind);
        Assert.Equal("Svc.StepB", timeline.Entries[3].Symbol);
        Assert.Equal(50.0, timeline.Entries[3].StartOffsetMs);
    }

    [Fact]
    public void Compare_ClassifiesImprovedRegressedUnchangedAddedAndRemoved()
    {
        var baseline = new AnalysisReport
        {
            Session = "s-base",
            DurationMs = 500,
            Symbols =
            [
                new SymbolStats { Symbol = "Svc.FastNow", Signature = "Svc.FastNow()", Calls = 4, TotalElapsedMs = 200, MeanMs = 50, P95Ms = 60 },
                new SymbolStats { Symbol = "Svc.SlowerNow", Signature = "Svc.SlowerNow()", Calls = 1, TotalElapsedMs = 50, MeanMs = 50, P95Ms = 50 },
                new SymbolStats { Symbol = "Svc.Same", Signature = "Svc.Same()", Calls = 1, TotalElapsedMs = 100, MeanMs = 100, P95Ms = 100 },
                new SymbolStats { Symbol = "Svc.Removed", Signature = "Svc.Removed()", Calls = 1, TotalElapsedMs = 30, MeanMs = 30, P95Ms = 30 }
            ]
        };

        var current = new AnalysisReport
        {
            Session = "s-curr",
            DurationMs = 320,
            Symbols =
            [
                new SymbolStats { Symbol = "Svc.FastNow", Signature = "Svc.FastNow()", Calls = 1, TotalElapsedMs = 40, MeanMs = 40, P95Ms = 40 },
                new SymbolStats { Symbol = "Svc.SlowerNow", Signature = "Svc.SlowerNow()", Calls = 2, TotalElapsedMs = 120, MeanMs = 60, P95Ms = 70 },
                new SymbolStats { Symbol = "Svc.Same", Signature = "Svc.Same()", Calls = 1, TotalElapsedMs = 102, MeanMs = 102, P95Ms = 102 },
                new SymbolStats { Symbol = "Svc.Added", Signature = "Svc.Added()", Calls = 1, TotalElapsedMs = 25, MeanMs = 25, P95Ms = 25 }
            ]
        };

        var cmp = TimelineAndComparisonEngine.Compare(baseline, current);

        Assert.Equal(-180, cmp.DurationDeltaMs);
        Assert.Equal(-36.0, cmp.DurationDeltaPercent);
        Assert.Equal(1, cmp.ImprovedCount);
        Assert.Equal(1, cmp.RegressedCount);
        Assert.Equal(1, cmp.UnchangedCount);
        Assert.Equal(1, cmp.AddedCount);
        Assert.Equal(1, cmp.RemovedCount);

        var fast = Assert.Single(cmp.Symbols, s => s.Symbol == "Svc.FastNow");
        Assert.Equal("improved", fast.Classification);
        Assert.Equal(-160, fast.TotalDeltaMs);
        Assert.Equal(-80.0, fast.TotalDeltaPercent);

        var slow = Assert.Single(cmp.Symbols, s => s.Symbol == "Svc.SlowerNow");
        Assert.Equal("regressed", slow.Classification);
        Assert.Equal(70, slow.TotalDeltaMs);

        var same = Assert.Single(cmp.Symbols, s => s.Symbol == "Svc.Same");
        Assert.Equal("unchanged", same.Classification);

        var added = Assert.Single(cmp.Symbols, s => s.Symbol == "Svc.Added");
        Assert.Equal("added", added.Classification);

        var removed = Assert.Single(cmp.Symbols, s => s.Symbol == "Svc.Removed");
        Assert.Equal("removed", removed.Classification);
    }
}
