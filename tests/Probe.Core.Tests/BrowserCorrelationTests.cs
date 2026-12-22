using System.Text.Json;
using Probe.Analysis;
using Probe.Core.Diagnostics;
using Probe.Core.Json;
using Probe.Core.Manifest;
using Probe.Core.Telemetry;
using Xunit;

namespace Probe.Core.Tests;

public sealed class BrowserCorrelationTests
{
    private static readonly long BaseUtc = new DateTime(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc).Ticks;

    private static ProbeEvent MakeEvent(long id, string traceId, double startMs, double durationMs) => new()
    {
        SessionId = "s-corr",
        ProcessId = 1,
        TraceId = traceId,
        SpanId = $"sp-{id}",
        InvocationId = id,
        ProbeId = "p-1",
        StartUtcTicks = BaseUtc + (long)(startMs * TimeSpan.TicksPerMillisecond),
        StartTimestamp = (long)(startMs * 1000),
        EndTimestamp = (long)((startMs + durationMs) * 1000),
        TimestampFrequency = 1_000_000,
        DurationMs = durationMs
    };

    private static ProbeManifest MakeManifest() => new()
    {
        Session = "s-corr",
        Probes = [new ProbeMetadata { ProbeId = "p-1", SymbolDisplay = "Svc.Run", Signature = "App.Svc.Run()" }]
    };

    [Fact]
    public void BrowserCorrelation_OverlappingMatchedSpans_CountsOverlapOnceAndComputesResidual()
    {
        // Browser 300 ms, matched spans [0,100] and [50,180] ms -> envelope 180 ms, residual 120 ms
        var events = new List<ProbeEvent>
        {
            MakeEvent(1, "trace-A", 0, 100),
            MakeEvent(2, "trace-A", 50, 130)
        };
        var measurements = new List<BrowserPaintMeasurement>
        {
            new() { Scenario = "Click", TraceId = "trace-A", ActionToPaintMs = 300 }
        };

        var report = new SessionAnalyzer().Analyze(MakeManifest(), events, [], browserMeasurements: measurements);
        var corr = Assert.Single(report.BrowserCorrelations);

        Assert.Equal(BrowserCorrelationStatus.Matched, corr.Status);
        Assert.Equal(2, corr.MatchedSpanCount);
        Assert.Equal(180.0, corr.ServerSpanEnvelopeMs);
        Assert.Equal(120.0, corr.ResidualMs);
    }

    [Fact]
    public void BrowserCorrelation_MissingTraceIdInLongSession_ReturnsNullDerivedFields()
    {
        // Browser 300 ms, session 10 s, no trace ID -> MissingTraceId, both derived fields null
        var events = new List<ProbeEvent>
        {
            MakeEvent(1, "trace-other", 0, 10_000)
        };
        var measurements = new List<BrowserPaintMeasurement>
        {
            new() { Scenario = "NoTraceClick", TraceId = null, ActionToPaintMs = 300 }
        };

        var report = new SessionAnalyzer().Analyze(MakeManifest(), events, [], browserMeasurements: measurements);
        var corr = Assert.Single(report.BrowserCorrelations);

        Assert.Equal(BrowserCorrelationStatus.MissingTraceId, corr.Status);
        Assert.Null(corr.ServerSpanEnvelopeMs);
        Assert.Null(corr.ResidualMs);

        // Verify JSON preserves explicit null (distinct from 0) and Markdown renders "unknown"
        var json = JsonSerializer.Serialize(corr, ProbeJson.Pretty);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("serverSpanEnvelopeMs").ValueKind);
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("residualMs").ValueKind);

        var md = MarkdownReportExporter.Export(report);
        Assert.Contains("unknown", md);
    }

    [Fact]
    public void BrowserCorrelation_UnmatchedTraceId_ReturnsNullDerivedFields()
    {
        // Trace ID supplied, only unrelated events present -> UnmatchedTraceId, both derived fields null
        var events = new List<ProbeEvent>
        {
            MakeEvent(1, "trace-unrelated", 0, 500)
        };
        var measurements = new List<BrowserPaintMeasurement>
        {
            new() { Scenario = "UnmatchedClick", TraceId = "trace-missing", ActionToPaintMs = 300 }
        };

        var report = new SessionAnalyzer().Analyze(MakeManifest(), events, [], browserMeasurements: measurements);
        var corr = Assert.Single(report.BrowserCorrelations);

        Assert.Equal(BrowserCorrelationStatus.UnmatchedTraceId, corr.Status);
        Assert.Null(corr.ServerSpanEnvelopeMs);
        Assert.Null(corr.ResidualMs);
    }

    [Fact]
    public void BrowserCorrelation_ServerExceedsBrowser_PreservesEnvelopeAndFlagsInconsistentWindow()
    {
        // Matched trace spans 450 ms, browser 300 ms -> preserve 450 ms, flag inconsistentWindow, residual null
        var events = new List<ProbeEvent>
        {
            MakeEvent(1, "trace-long", 0, 450)
        };
        var measurements = new List<BrowserPaintMeasurement>
        {
            new() { Scenario = "FastPaintSlowBg", TraceId = "trace-long", ActionToPaintMs = 300 }
        };

        var report = new SessionAnalyzer().Analyze(MakeManifest(), events, [], browserMeasurements: measurements);
        var corr = Assert.Single(report.BrowserCorrelations);

        Assert.Equal(BrowserCorrelationStatus.InconsistentWindow, corr.Status);
        Assert.Equal(450.0, corr.ServerSpanEnvelopeMs);
        Assert.Null(corr.ResidualMs);
    }

    [Fact]
    public void BrowserCorrelation_TwoDistinctTracesInOneSession_EachUsesOnlyOwnEvents()
    {
        var events = new List<ProbeEvent>
        {
            MakeEvent(1, "trace-1", 0, 80),
            MakeEvent(2, "trace-1", 20, 100),   // envelope [0, 120] = 120 ms
            MakeEvent(3, "trace-2", 5000, 250)  // envelope [5000, 5250] = 250 ms
        };
        var measurements = new List<BrowserPaintMeasurement>
        {
            new() { Scenario = "Action1", TraceId = "trace-1", ActionToPaintMs = 200 },
            new() { Scenario = "Action2", TraceId = "trace-2", ActionToPaintMs = 250 } // exact 0.0 residual!
        };

        var report = new SessionAnalyzer().Analyze(MakeManifest(), events, [], browserMeasurements: measurements);
        Assert.Equal(2, report.BrowserCorrelations.Count);

        var c1 = report.BrowserCorrelations[0];
        Assert.Equal(BrowserCorrelationStatus.Matched, c1.Status);
        Assert.Equal(120.0, c1.ServerSpanEnvelopeMs);
        Assert.Equal(80.0, c1.ResidualMs);

        var c2 = report.BrowserCorrelations[1];
        Assert.Equal(BrowserCorrelationStatus.Matched, c2.Status);
        Assert.Equal(250.0, c2.ServerSpanEnvelopeMs);
        Assert.Equal(0.0, c2.ResidualMs); // genuinely zero, NOT null!

        var json = JsonSerializer.Serialize(c2, ProbeJson.Pretty);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(JsonValueKind.Number, doc.RootElement.GetProperty("residualMs").ValueKind);
        Assert.Equal(0.0, doc.RootElement.GetProperty("residualMs").GetDouble());
    }
}
