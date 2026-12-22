namespace Probe.Core.Diagnostics;

public sealed class RuntimeDiagnosticsSample
{
    public string SessionId { get; set; } = string.Empty;
    public int ProcessId { get; set; }
    public DateTime TimestampUtc { get; set; }
    public long TimestampUtcTicks { get; set; }
    public double? CpuUsagePercent { get; set; }
    public double? WorkingSetMb { get; set; }
    public double? GcHeapSizeMb { get; set; }
    public long? Gen0Collections { get; set; }
    public long? Gen1Collections { get; set; }
    public long? Gen2Collections { get; set; }
    public double? TimeInGcPercent { get; set; }
    public long? AllocationRateBytes { get; set; }
    public long? LockContentionCount { get; set; }
    public long? ThreadPoolThreadCount { get; set; }
    public long? ThreadPoolQueueLength { get; set; }
    public long? ExceptionCount { get; set; }
}

public sealed class BrowserPaintMeasurement
{
    public string Scenario { get; set; } = string.Empty;
    public string? Url { get; set; }
    public string? TraceId { get; set; }
    public DateTime ActionStartUtc { get; set; }
    public DateTime PaintCompleteUtc { get; set; }
    public double ActionToPaintMs { get; set; }
    public double? FirstContentfulPaintMs { get; set; }
    public double? LargestContentfulPaintMs { get; set; }
    public double? DomContentLoadedMs { get; set; }
    public string? BrowserName { get; set; }
}
