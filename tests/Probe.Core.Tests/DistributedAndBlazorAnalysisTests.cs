using Probe.Analysis;
using Probe.Core.Manifest;
using Probe.Core.Telemetry;
using Xunit;

namespace Probe.Core.Tests;

public sealed class DistributedAndBlazorAnalysisTests
{
    [Fact]
    public void SessionAnalyzer_StitchesCrossProcessW3CTraceIntoUnifiedCallTree()
    {
        const long freq = 1_000_000;
        var t0 = DateTime.UtcNow.Ticks;

        var manifest = new ProbeManifest
        {
            Session = "dist-test",
            Probes =
            [
                new ProbeMetadata { ProbeId = "p-blazor", Project = "Web", Type = "Web.EventHistory", Method = "OnParametersSetAsync", SymbolDisplay = "EventHistory.OnParametersSetAsync", Signature = "Web.EventHistory.OnParametersSetAsync()", RelativeFilePath = "EventHistory.razor.cs", StartLine = 25 },
                new ProbeMetadata { ProbeId = "p-api", Project = "Api", Type = "Api.OrderService", Method = "LoadAsync", SymbolDisplay = "OrderService.LoadAsync", Signature = "Api.OrderService.LoadAsync()", RelativeFilePath = "OrderService.cs", StartLine = 14 }
            ]
        };

        var events = new List<ProbeEvent>
        {
            // Process 101 (Blazor): TraceId = "trace-abc", SpanId = "span-blazor-1"
            new()
            {
                SessionId = "dist-test", ProcessId = 101, TraceId = "trace-abc", SpanId = "span-blazor-1", ParentSpanId = null,
                InvocationId = 1, ParentInvocationId = null, ProbeId = "p-blazor",
                StartUtcTicks = t0, StartTimestamp = 0, EndTimestamp = 120_000, TimestampFrequency = freq, DurationMs = 120.0
            },
            // Process 202 (API): arrives with W3C ParentSpanId = "span-blazor-1", same TraceId = "trace-abc"
            new()
            {
                SessionId = "dist-test", ProcessId = 202, TraceId = "trace-abc", SpanId = "span-api-1", ParentSpanId = "span-blazor-1",
                InvocationId = 1, ParentInvocationId = null, ProbeId = "p-api",
                StartUtcTicks = t0 + 15 * TimeSpan.TicksPerMillisecond, StartTimestamp = 500_000, EndTimestamp = 580_000, TimestampFrequency = freq, DurationMs = 80.0
            }
        };

        var analyzer = new SessionAnalyzer();
        var report = analyzer.Analyze(manifest, events, []);

        // Stitched into a single root node with a cross-process child!
        var root = Assert.Single(report.CallTree);
        Assert.Equal(101, root.ProcessId);
        var remoteChild = Assert.Single(root.Children);
        Assert.Equal(202, remoteChild.ProcessId);
        Assert.True(remoteChild.IsCrossProcessChild);
        Assert.Equal("OrderService.LoadAsync", remoteChild.Symbol);

        var trace = Assert.Single(report.DistributedTraces);
        Assert.Equal("trace-abc", trace.TraceId);
        Assert.Equal([101, 202], trace.ProcessIds);
        Assert.Equal(1, trace.CrossProcessLinks);
    }

    [Fact]
    public void BlazorDiagnosticsAnalyzer_DetectsRepeatedLifecycleDuplicateLoadsAndStateHasChanged()
    {
        const long freq = 1_000_000;
        var t0 = DateTime.UtcNow.Ticks;

        var manifest = new ProbeManifest
        {
            Session = "blazor-diag",
            Probes =
            [
                new ProbeMetadata { ProbeId = "p-init", ProbeKind = "method", Type = "Web.Page", Method = "OnInitializedAsync", SymbolDisplay = "Page.OnInitializedAsync", Signature = "Web.Page.OnInitializedAsync()", RelativeFilePath = "Page.razor.cs", StartLine = 10 },
                new ProbeMetadata { ProbeId = "p-param", ProbeKind = "method", Type = "Web.Page", Method = "OnParametersSetAsync", SymbolDisplay = "Page.OnParametersSetAsync", Signature = "Web.Page.OnParametersSetAsync()", RelativeFilePath = "Page.razor.cs", StartLine = 20 },
                new ProbeMetadata { ProbeId = "p-svc", ProbeKind = "method", Type = "Web.Client", Method = "FetchAsync", SymbolDisplay = "Client.FetchAsync", Signature = "Web.Client.FetchAsync()", RelativeFilePath = "Client.cs", StartLine = 12 },
                new ProbeMetadata { ProbeId = "p-shc", ProbeKind = "invocation", Type = "Web.Page", Method = "Refresh", SymbolDisplay = "Page.Refresh [call ComponentBase.StateHasChanged @L35]", Detail = "ComponentBase.StateHasChanged", RelativeFilePath = "Page.razor.cs", StartLine = 35 }
            ]
        };

        var events = new List<ProbeEvent>
        {
            new() { ProcessId = 1, InvocationId = 1, ProbeId = "p-init", StartUtcTicks = t0, StartTimestamp = 0, EndTimestamp = 30_000, TimestampFrequency = freq, DurationMs = 30 },
            new() { ProcessId = 1, InvocationId = 2, ParentInvocationId = 1, ProbeId = "p-svc", StartUtcTicks = t0 + 1000, StartTimestamp = 1000, EndTimestamp = 25_000, TimestampFrequency = freq, DurationMs = 24 },
            new() { ProcessId = 1, InvocationId = 3, ProbeId = "p-param", StartUtcTicks = t0 + 40_000, StartTimestamp = 40_000, EndTimestamp = 70_000, TimestampFrequency = freq, DurationMs = 30 },
            new() { ProcessId = 1, InvocationId = 4, ParentInvocationId = 3, ProbeId = "p-svc", StartUtcTicks = t0 + 41_000, StartTimestamp = 41_000, EndTimestamp = 65_000, TimestampFrequency = freq, DurationMs = 24 },
            new() { ProcessId = 1, InvocationId = 5, ProbeId = "p-param", StartUtcTicks = t0 + 80_000, StartTimestamp = 80_000, EndTimestamp = 110_000, TimestampFrequency = freq, DurationMs = 30 },
            new() { ProcessId = 1, InvocationId = 6, ParentInvocationId = 5, ProbeId = "p-svc", StartUtcTicks = t0 + 81_000, StartTimestamp = 81_000, EndTimestamp = 105_000, TimestampFrequency = freq, DurationMs = 24 },
            new() { ProcessId = 1, InvocationId = 7, ProbeId = "p-shc", EventType = "invocation", StartUtcTicks = t0 + 120_000, StartTimestamp = 120_000, EndTimestamp = 121_000, TimestampFrequency = freq, DurationMs = 1 },
            new() { ProcessId = 1, InvocationId = 8, ProbeId = "p-shc", EventType = "invocation", StartUtcTicks = t0 + 122_000, StartTimestamp = 122_000, EndTimestamp = 123_000, TimestampFrequency = freq, DurationMs = 1 },
            new() { ProcessId = 1, InvocationId = 9, ProbeId = "p-shc", EventType = "invocation", StartUtcTicks = t0 + 124_000, StartTimestamp = 124_000, EndTimestamp = 125_000, TimestampFrequency = freq, DurationMs = 1 }
        };

        var analyzer = new SessionAnalyzer();
        var report = analyzer.Analyze(manifest, events, []);

        Assert.NotNull(report.BlazorDiagnostics);
        var diag = report.BlazorDiagnostics!;
        Assert.Equal(3, diag.LifecycleEventCount);
        Assert.Equal(3, diag.StateHasChangedCallCount);
        Assert.Contains(diag.Findings, f => f.Kind == "RepeatedParameterProcessing");
        Assert.Contains(diag.Findings, f => f.Kind == "DuplicateLifecycleDataLoading");
        Assert.Contains(diag.Findings, f => f.Kind == "ExcessiveRenderRequests");
        Assert.Contains("Playwright", diag.RenderBoundaryNote);
    }
}
