namespace Probe.Core.Telemetry;

public enum ProbeEventOutcome
{
    Completed = 0,
    Faulted = 1,
    Canceled = 2
}

public sealed class ProbeEvent
{
    public string SessionId { get; set; } = string.Empty;
    public int ProcessId { get; set; }
    public string TraceId { get; set; } = string.Empty;
    public string SpanId { get; set; } = string.Empty;
    public string? ParentSpanId { get; set; }
    public long InvocationId { get; set; }
    public long? ParentInvocationId { get; set; }
    public string ProbeId { get; set; } = string.Empty;
    public string EventType { get; set; } = "method";
    public long StartUtcTicks { get; set; }
    public long StartTimestamp { get; set; }
    public long EndTimestamp { get; set; }
    public long TimestampFrequency { get; set; }
    public double DurationMs { get; set; }
    public int ThreadId { get; set; }
    public ProbeEventOutcome Outcome { get; set; }
    public string? ExceptionType { get; set; }
    public long? IterationCount { get; set; }
    public double? MaxIterationMs { get; set; }
    public long? ObservedValue { get; set; }
    public string? ObservedValueKind { get; set; }
}

public sealed class RuntimeProcessStats
{
    public string SessionId { get; set; } = string.Empty;
    public int ProcessId { get; set; }
    public long TotalRecorded { get; set; }
    public long TotalWritten { get; set; }
    public long DroppedEvents { get; set; }
    public long WriteErrors { get; set; }
    public long TimestampFrequency { get; set; }
    public DateTime StartedUtc { get; set; }
    public DateTime FlushedUtc { get; set; }
}

public sealed class SessionMetadata
{
    public string SessionId { get; set; } = string.Empty;
    public string PlanSession { get; set; } = string.Empty;
    public string? Scenario { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? CompletedUtc { get; set; }
    public string WorkspacePath { get; set; } = string.Empty;
    public string ManifestPath { get; set; } = string.Empty;
    public string? TargetProject { get; set; }
    public string? TargetAssemblyPath { get; set; }
    public int? ExitCode { get; set; }
    public string Status { get; set; } = "created";
    public List<int> ProcessIds { get; set; } = [];
}

public sealed class SessionQuality
{
    public long DroppedEvents { get; set; }
    public int IncompleteSpans { get; set; }
    public int OrphanSpans { get; set; }
    public int UnknownProbeEvents { get; set; }
    public long WriteErrors { get; set; }
    public bool StaleSourcesDetected { get; set; }
    public List<string> Notes { get; set; } = [];
}
