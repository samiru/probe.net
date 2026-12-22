using System.Diagnostics;

namespace Probe.Runtime;

/// <summary>
/// Aggregates loop execution metrics (total elapsed duration, iteration count, and maximum
/// single-iteration duration) into a single telemetry event upon loop exit, avoiding
/// per-iteration event storms and per-iteration heap allocations.
/// </summary>
public struct ProbeLoopScope : IDisposable
{
    private bool _active;
    private readonly string _probeId;
    private readonly InvocationFrame? _previousFrame;
    private readonly InvocationFrame? _currentFrame;
    private readonly long _startUtcTicks;
    private readonly long _startTimestamp;
    private readonly int _threadId;
    private long _iterationCount;
    private long _currentIterationStart;
    private long _maxIterationTicks;
    private byte _outcome;
    private string? _exceptionType;

    private ProbeLoopScope(
        string probeId,
        InvocationFrame? previousFrame,
        InvocationFrame currentFrame,
        long startUtcTicks,
        long startTimestamp,
        int threadId)
    {
        _active = true;
        _probeId = probeId;
        _previousFrame = previousFrame;
        _currentFrame = currentFrame;
        _startUtcTicks = startUtcTicks;
        _startTimestamp = startTimestamp;
        _threadId = threadId;
        _iterationCount = 0;
        _currentIterationStart = 0;
        _maxIterationTicks = 0;
        _outcome = 0;
        _exceptionType = null;
    }

    public static ProbeLoopScope Enter(string probeId)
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

            return new ProbeLoopScope(probeId, previous, frame, startUtcTicks, startTimestamp, threadId);
        }
        catch
        {
            return default;
        }
    }

    public void BeginIteration()
    {
        if (!_active)
        {
            return;
        }

        _iterationCount++;
        _currentIterationStart = Stopwatch.GetTimestamp();
    }

    public void EndIteration()
    {
        if (!_active)
        {
            return;
        }

        var iterTicks = Stopwatch.GetTimestamp() - _currentIterationStart;
        if (iterTicks > _maxIterationTicks)
        {
            _maxIterationTicks = iterTicks;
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
                "loop",
                _startUtcTicks,
                _startTimestamp,
                endTimestamp,
                _threadId,
                _outcome,
                _exceptionType,
                _iterationCount,
                _iterationCount > 0 ? _maxIterationTicks : 0L);

            ProbeRuntime.Record(in record);
        }
        catch
        {
            // Never propagate instrumentation failures into target application code.
        }
    }
}
