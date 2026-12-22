namespace Probe.Runtime;

internal readonly record struct ProbeEventRecord(
    long InvocationId,
    long? ParentInvocationId,
    string TraceId,
    string SpanId,
    string? ParentSpanId,
    string ProbeId,
    string EventType,
    long StartUtcTicks,
    long StartTimestamp,
    long EndTimestamp,
    int ThreadId,
    byte Outcome,
    string? ExceptionType,
    long? IterationCount = null,
    long? MaxIterationTicks = null,
    long? ObservedValue = null,
    string? ObservedValueKind = null);

internal sealed class InvocationFrame
{
    public InvocationFrame(
        long invocationId,
        long? parentInvocationId,
        string traceId,
        string spanId,
        string? parentSpanId)
    {
        InvocationId = invocationId;
        ParentInvocationId = parentInvocationId;
        TraceId = traceId;
        SpanId = spanId;
        ParentSpanId = parentSpanId;
    }

    public long InvocationId { get; }
    public long? ParentInvocationId { get; }
    public string TraceId { get; }
    public string SpanId { get; }
    public string? ParentSpanId { get; }
}

public sealed class ProbeRuntimeOptions
{
    public string SessionId { get; set; } = "default";
    public string? OutputPath { get; set; }
    public string? StatsPath { get; set; }
    public string? DiagnosticsOutputPath { get; set; }
    public string? CollectorPipeName { get; set; }
    public string? ManifestPath { get; set; }
    public bool Enabled { get; set; }
    public int BufferCapacity { get; set; } = 65536;
    public bool CaptureExceptions { get; set; } = true;
    public bool CaptureThreadId { get; set; } = true;
    public bool EnableActivityPropagation { get; set; } = true;
    public bool CaptureRuntimeDiagnostics { get; set; } = false;
    public IReadOnlyCollection<string>? InitiallyDisabledProbes { get; set; }
    public IReadOnlyCollection<string>? InitiallyEnabledProbesOnly { get; set; }
}

public sealed record ProbeRuntimeStatsSnapshot(
    string SessionId,
    int ProcessId,
    bool IsEnabled,
    long TotalRecorded,
    long TotalWritten,
    long DroppedEvents,
    long WriteErrors,
    string? OutputPath,
    string? CollectorPipeName = null,
    bool CollectorConnected = false);
