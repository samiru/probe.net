using System.Text.Json.Serialization;
using Probe.Core.Collector;
using Probe.Core.Diagnostics;
using Probe.Core.Telemetry;

namespace Probe.Analysis;

public sealed class AnalysisReport
{
    public string Session { get; set; } = string.Empty;
    public string? Scenario { get; set; }
    public double DurationMs { get; set; }
    public int EventCount { get; set; }
    public List<HotspotEntry> Hotspots { get; set; } = [];
    public List<SymbolStats> Symbols { get; set; } = [];
    public List<CallTreeNode> CallTree { get; set; } = [];
    public List<ScenarioMarker> Markers { get; set; } = [];
    public List<DistributedTraceSummary> DistributedTraces { get; set; } = [];
    public BlazorDiagnosticsReport? BlazorDiagnostics { get; set; }
    public RuntimeDiagnosticsSummary? RuntimeDiagnostics { get; set; }
    public List<BrowserCorrelationEntry> BrowserCorrelations { get; set; } = [];
    public SessionQuality Quality { get; set; } = new();
    public string MeasurementNote { get; set; } =
        "Durations represent observed wall-clock elapsed time. Exclusive/unexplained elapsed time is calculated via union of direct child intervals and is not CPU time.";
}

public sealed class RuntimeDiagnosticsSummary
{
    public int SampleCount { get; set; }
    public double? PeakCpuPercent { get; set; }
    public double? MeanCpuPercent { get; set; }
    public double? PeakWorkingSetMb { get; set; }
    public double? PeakGcHeapMb { get; set; }
    public long Gen0Delta { get; set; }
    public long Gen1Delta { get; set; }
    public long Gen2Delta { get; set; }
    public long PeakAllocationRateBytes { get; set; }
    public long LockContentionDelta { get; set; }
    public long PeakThreadPoolThreads { get; set; }
    public long PeakThreadPoolQueueLength { get; set; }
    public long RuntimeExceptionCount { get; set; }
    public string ObservationNote { get; set; } =
        "Runtime diagnostics reflect observed System.Runtime EventCounter / GC / ThreadPool counters; causal attribution to specific spans requires correlation with call-tree timings.";
}

public enum BrowserCorrelationStatus
{
    Matched,
    MissingTraceId,
    UnmatchedTraceId,
    InconsistentWindow
}

public sealed class BrowserCorrelationEntry
{
    public string Scenario { get; set; } = string.Empty;
    public string? Url { get; set; }
    public string? TraceId { get; set; }
    public BrowserCorrelationStatus Status { get; set; }
    public string StatusReason { get; set; } = string.Empty;
    public int MatchedSpanCount { get; set; }
    public double BrowserActionToPaintMs { get; set; }
    public double? FirstContentfulPaintMs { get; set; }
    public double? LargestContentfulPaintMs { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public double? ServerSpanEnvelopeMs { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public double? ResidualMs { get; set; }
    public string BoundaryNote { get; set; } =
        "ServerSpanEnvelopeMs is the earliest-start to latest-end envelope of spans matching traceId (overlapping spans counted once; may include internal gaps). ResidualMs (when non-null) is BrowserActionToPaintMs minus ServerSpanEnvelopeMs and can include network transit, scheduling, unobserved server work, and browser layout/paint.";
}

public sealed class DistributedTraceSummary
{
    public string TraceId { get; set; } = string.Empty;
    public List<int> ProcessIds { get; set; } = [];
    public int SpanCount { get; set; }
    public double DurationMs { get; set; }
    public int CrossProcessLinks { get; set; }
    public string VisibilityNote { get; set; } =
        "Cross-process correlation includes only processes streaming telemetry to this session; uninstrumented remote services are outside visibility.";
}

public sealed class BlazorDiagnosticsReport
{
    public int LifecycleEventCount { get; set; }
    public int StateHasChangedCallCount { get; set; }
    public List<BlazorFinding> Findings { get; set; } = [];
    public string RenderBoundaryNote { get; set; } =
        "Measured Blazor durations reflect server-side lifecycle execution and StateHasChanged render requests; actual browser paint completion requires client-side correlation (e.g. Playwright).";
}

public sealed class BlazorFinding
{
    public string Kind { get; set; } = string.Empty;
    public string Component { get; set; } = string.Empty;
    public string Symbol { get; set; } = string.Empty;
    public int Calls { get; set; }
    public string File { get; set; } = string.Empty;
    public int Line { get; set; }
    public string Detail { get; set; } = string.Empty;
}

public sealed class HotspotEntry
{
    public string ProbeId { get; set; } = string.Empty;
    public string ProbeKind { get; set; } = "method";
    public string Symbol { get; set; } = string.Empty;
    public string Signature { get; set; } = string.Empty;
    public double DurationMs { get; set; }
    public int Calls { get; set; }
    public string File { get; set; } = string.Empty;
    public int Line { get; set; }
    public double UnexplainedElapsedMs { get; set; }
    public double ParallelOverlapMs { get; set; }
    public double MeanMs { get; set; }
    public double P95Ms { get; set; }
    public double MaxMs { get; set; }
    public long? TotalIterations { get; set; }
    public double? AvgIterationMs { get; set; }
    public double? MaxIterationMs { get; set; }
    public int Exceptions { get; set; }
    public int Cancellations { get; set; }
    public List<string> AvailableProbeTypes { get; set; } = [];
}

public sealed class SymbolStats
{
    public string ProbeId { get; set; } = string.Empty;
    public string ProbeKind { get; set; } = "method";
    public string Symbol { get; set; } = string.Empty;
    public string Signature { get; set; } = string.Empty;
    public string Namespace { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    public string Method { get; set; } = string.Empty;
    public string File { get; set; } = string.Empty;
    public int Line { get; set; }
    public bool IsAsync { get; set; }
    public int Calls { get; set; }
    public double TotalElapsedMs { get; set; }
    public double MinMs { get; set; }
    public double MaxMs { get; set; }
    public double MeanMs { get; set; }
    public double MedianMs { get; set; }
    public double P90Ms { get; set; }
    public double P95Ms { get; set; }
    public double P99Ms { get; set; }
    public double TotalExclusiveMs { get; set; }
    public double TotalParallelOverlapMs { get; set; }
    public long? TotalIterations { get; set; }
    public double? AvgIterationMs { get; set; }
    public double? MaxIterationMs { get; set; }
    public int ExceptionCount { get; set; }
    public int CancellationCount { get; set; }
    public List<string> AvailableProbeTypes { get; set; } = [];
}

public sealed class CallTreeNode
{
    public long InvocationId { get; set; }
    public int ProcessId { get; set; }
    public string TraceId { get; set; } = string.Empty;
    public string SpanId { get; set; } = string.Empty;
    public bool IsCrossProcessChild { get; set; }
    public string ProbeId { get; set; } = string.Empty;
    public string ProbeKind { get; set; } = "method";
    public string Symbol { get; set; } = string.Empty;
    public string Signature { get; set; } = string.Empty;
    public string File { get; set; } = string.Empty;
    public int Line { get; set; }
    public double StartOffsetMs { get; set; }
    public double DurationMs { get; set; }
    public double ExclusiveElapsedMs { get; set; }
    public double ParallelOverlapMs { get; set; }
    public long? IterationCount { get; set; }
    public double? MaxIterationMs { get; set; }
    public ProbeEventOutcome Outcome { get; set; }
    public string? ExceptionType { get; set; }
    public int ThreadId { get; set; }
    public List<CallTreeNode> Children { get; set; } = [];
}

public sealed class QueryFilter
{
    public string? MethodPattern { get; set; }
    public string? TypePattern { get; set; }
    public string? NamespacePattern { get; set; }
    public string? ProbeId { get; set; }
    public ProbeEventOutcome? Outcome { get; set; }
    public double? MinDurationMs { get; set; }
}

public sealed class QueryResult
{
    public string Session { get; set; } = string.Empty;
    public int MatchedEventCount { get; set; }
    public List<SymbolStats> MatchedSymbols { get; set; } = [];
    public List<QueriedInvocation> Invocations { get; set; } = [];
}

public sealed class QueriedInvocation
{
    public long InvocationId { get; set; }
    public long? ParentInvocationId { get; set; }
    public string ProbeId { get; set; } = string.Empty;
    public string Symbol { get; set; } = string.Empty;
    public string File { get; set; } = string.Empty;
    public int Line { get; set; }
    public double DurationMs { get; set; }
    public double ExclusiveElapsedMs { get; set; }
    public ProbeEventOutcome Outcome { get; set; }
    public string? ExceptionType { get; set; }
    public int ThreadId { get; set; }
}
