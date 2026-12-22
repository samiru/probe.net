using System.Diagnostics;

namespace Probe.Runtime;

public struct ProbeScope : IDisposable
{
    private bool _active;
    private readonly string _probeId;
    private readonly string _eventType;
    private readonly InvocationFrame? _previousFrame;
    private readonly InvocationFrame? _currentFrame;
    private readonly Activity? _ownedActivity;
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
        Activity? ownedActivity,
        long startUtcTicks,
        long startTimestamp,
        int threadId)
    {
        _active = true;
        _probeId = probeId;
        _eventType = eventType;
        _previousFrame = previousFrame;
        _currentFrame = currentFrame;
        _ownedActivity = ownedActivity;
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

            Activity? ownedActivity = null;
            string traceId;
            string spanId;
            string? parentSpanId;

            if (ProbeRuntime.EnableActivityPropagation && eventType is "method" or "await")
            {
                var ambientActivity = Activity.Current;

                // Start a W3C Activity (via ActivitySource if OpenTelemetry/listeners subscribe,
                // or a lightweight local Activity for W3C traceparent propagation across HttpClient).
                ownedActivity = ProbeRuntime.ActivitySource.StartActivity(probeId, ActivityKind.Internal);
                if (ownedActivity is null && eventType == "method")
                {
                    ownedActivity = new Activity("Probe." + probeId);
                    ownedActivity.SetIdFormat(ActivityIdFormat.W3C);
                    ownedActivity.Start();
                }

                if (ownedActivity is not null)
                {
                    traceId = ownedActivity.TraceId.ToHexString();
                    spanId = ownedActivity.SpanId.ToHexString();
                    if (previous is not null)
                    {
                        parentSpanId = previous.SpanId;
                    }
                    else if (ambientActivity is not null)
                    {
                        // Link to remote caller's SpanId (from incoming W3C traceparent) if present,
                        // otherwise to the ambient Activity's SpanId.
                        parentSpanId = ambientActivity.ParentSpanId != default
                            ? ambientActivity.ParentSpanId.ToHexString()
                            : ambientActivity.SpanId.ToHexString();
                    }
                    else
                    {
                        parentSpanId = null;
                    }
                }
                else
                {
                    traceId = ProbeRuntime.ResolveTraceId(previous);
                    spanId = ProbeRuntime.NextSpanId();
                    parentSpanId = previous?.SpanId ?? ResolveAmbientParentSpanId(ambientActivity);
                }
            }
            else
            {
                var ambientActivity = Activity.Current;
                traceId = ProbeRuntime.ResolveTraceId(previous);
                spanId = ProbeRuntime.NextSpanId();
                parentSpanId = previous?.SpanId ?? ResolveAmbientParentSpanId(ambientActivity);
            }

            var frame = new InvocationFrame(
                invocationId,
                previous?.InvocationId,
                traceId,
                spanId,
                parentSpanId);

            ProbeRuntime.CurrentFrame = frame;

            var startUtcTicks = DateTime.UtcNow.Ticks;
            var startTimestamp = Stopwatch.GetTimestamp();
            var threadId = ProbeRuntime.CaptureThreadId ? Environment.CurrentManagedThreadId : 0;

            return new ProbeScope(probeId, eventType, previous, frame, ownedActivity, startUtcTicks, startTimestamp, threadId);
        }
        catch
        {
            return default;
        }
    }

    public static void RecordBranchHit(string probeId) => RecordInstantEvent(probeId, "branch");

    public static void RecordCounter(string probeId) => RecordInstantEvent(probeId, "counter");

    /// <summary>
    /// Records safe, privacy-preserving numeric metadata (collection count, string length,
    /// boolean 0/1, numeric value, or null check 0/1) without serializing arbitrary objects.
    /// </summary>
    public static void RecordValue(string probeId, string valueKind, long numericValue)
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
                "value",
                nowUtc,
                ts,
                ts,
                threadId,
                0,
                null,
                null,
                null,
                numericValue,
                valueKind);

            ProbeRuntime.Record(in record);
        }
        catch
        {
            // Never propagate instrumentation failures into target application code.
        }
    }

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
        _ownedActivity?.SetStatus(ActivityStatusCode.Error, "Canceled");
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
        _ownedActivity?.SetStatus(ActivityStatusCode.Error, exception?.GetType().Name);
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
            _ownedActivity?.Dispose();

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

    private static string? ResolveAmbientParentSpanId(Activity? ambient)
    {
        if (ambient is null)
        {
            return null;
        }

        if (ambient.ParentSpanId != default)
        {
            return ambient.ParentSpanId.ToHexString();
        }

        return ambient.SpanId != default ? ambient.SpanId.ToHexString() : null;
    }
}
