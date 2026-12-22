using System.Diagnostics;

namespace Probe.Runtime;

public struct ProbeScope : IDisposable
{
    private bool _active;
    private readonly string _probeId;
    private readonly string _eventType;
    private readonly InvocationFrame? _previousFrame;
    private readonly InvocationFrame? _currentFrame;
    private readonly long _startUtcTicks;
    private readonly long _startTimestamp;
    private readonly int _threadId;
    private byte _outcome;
    private string? _exceptionType;

    private ProbeScope(
        string probeId,
        string eventType,
        InvocationFrame? previousFrame,
        InvocationFrame currentFrame,
        long startUtcTicks,
        long startTimestamp,
        int threadId)
    {
        _active = true;
        _probeId = probeId;
        _eventType = eventType;
        _previousFrame = previousFrame;
        _currentFrame = currentFrame;
        _startUtcTicks = startUtcTicks;
        _startTimestamp = startTimestamp;
        _threadId = threadId;
        _outcome = 0;
        _exceptionType = null;
    }

    public static ProbeScope Enter(string probeId, string eventType = "method")
    {
        try
        {
            if (!ProbeRuntime.IsProbeEnabled(probeId))
            {
                return default;
            }

            var previous = ProbeRuntime.CurrentFrame;
            var invocationId = ProbeRuntime.NextInvocationId();
            var traceId = ProbeRuntime.ResolveTraceId(previous);
            var spanId = ProbeRuntime.NextSpanId();

            var frame = new InvocationFrame(
                invocationId,
                previous?.InvocationId,
                traceId,
                spanId,
                previous?.SpanId);

            ProbeRuntime.CurrentFrame = frame;

            var startUtcTicks = DateTime.UtcNow.Ticks;
            var startTimestamp = Stopwatch.GetTimestamp();
            var threadId = ProbeRuntime.CaptureThreadId ? Environment.CurrentManagedThreadId : 0;

            return new ProbeScope(probeId, eventType, previous, frame, startUtcTicks, startTimestamp, threadId);
        }
        catch
        {
            return default;
        }
    }

    public static void RecordBranchHit(string probeId) => RecordInstantEvent(probeId, "branch");

    public static void RecordCounter(string probeId) => RecordInstantEvent(probeId, "counter");

    private static void RecordInstantEvent(string probeId, string eventType)
    {
        try
        {
            if (!ProbeRuntime.IsProbeEnabled(probeId))
            {
                return;
            }

            var parent = ProbeRuntime.CurrentFrame;
            var invocationId = ProbeRuntime.NextInvocationId();
            var traceId = ProbeRuntime.ResolveTraceId(parent);
            var spanId = ProbeRuntime.NextSpanId();
            var nowUtc = DateTime.UtcNow.Ticks;
            var ts = Stopwatch.GetTimestamp();
            var threadId = ProbeRuntime.CaptureThreadId ? Environment.CurrentManagedThreadId : 0;

            var record = new ProbeEventRecord(
                invocationId,
                parent?.InvocationId,
                traceId,
                spanId,
                parent?.SpanId,
                probeId,
                eventType,
                nowUtc,
                ts,
                ts,
                threadId,
                0,
                null);

            ProbeRuntime.Record(in record);
        }
        catch
        {
            // Never propagate instrumentation failures into target application code.
        }
    }

    public void RecordCanceled(OperationCanceledException? exception = null)
    {
        if (!_active)
        {
            return;
        }

        _outcome = 2;
        if (ProbeRuntime.CaptureExceptions && exception is not null)
        {
            _exceptionType = exception.GetType().FullName;
        }
    }

    public void RecordException(Exception? exception = null)
    {
        if (!_active)
        {
            return;
        }

        _outcome = 1;
        if (ProbeRuntime.CaptureExceptions && exception is not null)
        {
            _exceptionType = exception.GetType().FullName;
        }
    }

    public void Dispose()
    {
        if (!_active)
        {
            return;
        }

        _active = false;
        try
        {
            var endTimestamp = Stopwatch.GetTimestamp();
            ProbeRuntime.CurrentFrame = _previousFrame;

            if (_currentFrame is null)
            {
                return;
            }

            var record = new ProbeEventRecord(
                _currentFrame.InvocationId,
                _currentFrame.ParentInvocationId,
                _currentFrame.TraceId,
                _currentFrame.SpanId,
                _currentFrame.ParentSpanId,
                _probeId,
                _eventType,
                _startUtcTicks,
                _startTimestamp,
                endTimestamp,
                _threadId,
                _outcome,
                _exceptionType);

            ProbeRuntime.Record(in record);
        }
        catch
        {
            // Instrumentation failures must never propagate into target application code.
        }
    }
}
