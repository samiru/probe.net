using System.Diagnostics.Tracing;
using System.Text;
using System.Text.Json;

namespace Probe.Runtime;

/// <summary>
/// Lightweight in-process EventListener subscribing to standard .NET `System.Runtime`
/// EventCounters (CPU, GC heap, GC counts, allocation rate, lock contention, thread pool,
/// and runtime exceptions) with zero external dependencies and no elevated privileges.
/// </summary>
internal sealed class ProbeDiagnosticsListener : EventListener
{
    private readonly string _sessionId;
    private readonly int _processId;
    private readonly string? _outputPath;
    private readonly ProbeIpcClient? _ipcClient;
    private readonly int _intervalSec;
    private readonly object _writeLock = new();

    private StreamWriter? _writer;
    private volatile bool _disposed;

    // Aggregated counter values per sampling tick
    private double? _cpuPercent;
    private double? _workingSetMb;
    private double? _gcHeapMb;
    private long? _gen0;
    private long? _gen1;
    private long? _gen2;
    private double? _timeInGc;
    private long? _allocRate;
    private long? _lockContention;
    private long? _tpThreads;
    private long? _tpQueue;
    private long? _exceptions;
    private DateTime _lastFlushedUtc = DateTime.MinValue;

    public ProbeDiagnosticsListener(
        string sessionId,
        int processId,
        string? outputPath,
        ProbeIpcClient? ipcClient,
        int intervalSec = 1)
    {
        _sessionId = sessionId;
        _processId = processId;
        _outputPath = outputPath;
        _ipcClient = ipcClient;
        _intervalSec = Math.Max(1, intervalSec);

        try
        {
            if (!string.IsNullOrWhiteSpace(_outputPath))
            {
                var dir = Path.GetDirectoryName(_outputPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                var fs = new FileStream(_outputPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite, 8192);
                _writer = new StreamWriter(fs, new UTF8Encoding(false), 8192);
            }
        }
        catch
        {
            _writer = null;
        }

        // Subscribe if System.Runtime EventSource already exists
        foreach (var source in EventSource.GetSources())
        {
            TryEnableRuntimeSource(source);
        }

        // Write an immediate baseline snapshot using GC/Process metrics so short runs also have data
        EmitImmediateProcessSnapshot();
    }

    protected override void OnEventSourceCreated(EventSource eventSource)
    {
        TryEnableRuntimeSource(eventSource);
    }

    private void TryEnableRuntimeSource(EventSource source)
    {
        if (_disposed || !string.Equals(source.Name, "System.Runtime", StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            var args = new Dictionary<string, string?>
            {
                ["EventCounterIntervalSec"] = _intervalSec.ToString()
            };
            EnableEvents(source, EventLevel.Informational, EventKeywords.All, args);
        }
        catch
        {
            // Never throw from diagnostics subscription.
        }
    }

    protected override void OnEventWritten(EventWrittenEventArgs eventData)
    {
        if (_disposed || eventData.EventName != "EventCounters" || eventData.Payload is null || eventData.Payload.Count == 0)
        {
            return;
        }

        try
        {
            if (eventData.Payload[0] is not IDictionary<string, object> payload)
            {
                return;
            }

            if (!payload.TryGetValue("Name", out var nameObj) || nameObj is not string name)
            {
                return;
            }

            double? value = null;
            if (payload.TryGetValue("Mean", out var meanObj) && meanObj is not null)
            {
                value = Convert.ToDouble(meanObj);
            }
            else if (payload.TryGetValue("Increment", out var incObj) && incObj is not null)
            {
                value = Convert.ToDouble(incObj);
            }

            if (!value.HasValue)
            {
                return;
            }

            lock (_writeLock)
            {
                switch (name)
                {
                    case "cpu-usage": _cpuPercent = Math.Round(value.Value, 2); break;
                    case "working-set": _workingSetMb = Math.Round(value.Value, 2); break;
                    case "gc-heap-size": _gcHeapMb = Math.Round(value.Value, 2); break;
                    case "gen-0-gc-count": _gen0 = (long)value.Value; break;
                    case "gen-1-gc-count": _gen1 = (long)value.Value; break;
                    case "gen-2-gc-count": _gen2 = (long)value.Value; break;
                    case "time-in-gc": _timeInGc = Math.Round(value.Value, 2); break;
                    case "alloc-rate": _allocRate = (long)value.Value; break;
                    case "monitor-lock-contention-count": _lockContention = (long)value.Value; break;
                    case "threadpool-thread-count": _tpThreads = (long)value.Value; break;
                    case "threadpool-queue-length": _tpQueue = (long)value.Value; break;
                    case "exception-count": _exceptions = (long)value.Value; break;
                }

                var now = DateTime.UtcNow;
                if ((now - _lastFlushedUtc).TotalMilliseconds >= 500)
                {
                    _lastFlushedUtc = now;
                    WriteSnapshotLocked(now);
                }
            }
        }
        catch
        {
            // Fail-safe telemetry.
        }
    }

    public void EmitImmediateProcessSnapshot()
    {
        lock (_writeLock)
        {
            if (_disposed) return;

            _gcHeapMb ??= Math.Round(GC.GetTotalMemory(forceFullCollection: false) / (1024.0 * 1024.0), 3);
            _gen0 = GC.CollectionCount(0);
            _gen1 = GC.CollectionCount(1);
            _gen2 = GC.CollectionCount(2);
            _lockContention = Monitor.LockContentionCount;
            _tpThreads = ThreadPool.ThreadCount;
            _tpQueue = ThreadPool.PendingWorkItemCount;
            _allocRate ??= GC.GetTotalAllocatedBytes(precise: false);

            try
            {
                using var proc = System.Diagnostics.Process.GetCurrentProcess();
                _workingSetMb = Math.Round(proc.WorkingSet64 / (1024.0 * 1024.0), 2);
            }
            catch { }

            var now = DateTime.UtcNow;
            _lastFlushedUtc = now;
            WriteSnapshotLocked(now);
        }
    }

    private void WriteSnapshotLocked(DateTime nowUtc)
    {
        try
        {
            using var ms = new MemoryStream(256);
            using (var json = new Utf8JsonWriter(ms))
            {
                json.WriteStartObject();
                json.WriteString("sessionId", _sessionId);
                json.WriteNumber("processId", _processId);
                json.WriteString("timestampUtc", nowUtc.ToString("O"));
                json.WriteNumber("timestampUtcTicks", nowUtc.Ticks);
                if (_cpuPercent.HasValue) json.WriteNumber("cpuUsagePercent", _cpuPercent.Value);
                if (_workingSetMb.HasValue) json.WriteNumber("workingSetMb", _workingSetMb.Value);
                if (_gcHeapMb.HasValue) json.WriteNumber("gcHeapSizeMb", _gcHeapMb.Value);
                if (_gen0.HasValue) json.WriteNumber("gen0Collections", _gen0.Value);
                if (_gen1.HasValue) json.WriteNumber("gen1Collections", _gen1.Value);
                if (_gen2.HasValue) json.WriteNumber("gen2Collections", _gen2.Value);
                if (_timeInGc.HasValue) json.WriteNumber("timeInGcPercent", _timeInGc.Value);
                if (_allocRate.HasValue) json.WriteNumber("allocationRateBytes", _allocRate.Value);
                if (_lockContention.HasValue) json.WriteNumber("lockContentionCount", _lockContention.Value);
                if (_tpThreads.HasValue) json.WriteNumber("threadPoolThreadCount", _tpThreads.Value);
                if (_tpQueue.HasValue) json.WriteNumber("threadPoolQueueLength", _tpQueue.Value);
                if (_exceptions.HasValue) json.WriteNumber("exceptionCount", _exceptions.Value);
                json.WriteEndObject();
            }

            var line = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
            if (_writer is not null)
            {
                _writer.WriteLine(line);
                _writer.Flush();
            }

            _ipcClient?.TryEnqueueJsonLine($"{{\"type\":\"diagnostics\",\"payload\":{line}}}");
        }
        catch
        {
            // Never throw from diagnostics writer.
        }
    }

    public override void Dispose()
    {
        if (_disposed) return;
        EmitImmediateProcessSnapshot();
        _disposed = true;
        lock (_writeLock)
        {
            try
            {
                _writer?.Flush();
                _writer?.Dispose();
            }
            catch { }
            _writer = null;
        }
        base.Dispose();
    }
}
