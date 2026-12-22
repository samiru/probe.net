using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace Probe.Runtime;

public static class ProbeRuntime
{
    /// <summary>
    /// Standard .NET ActivitySource for seamless OpenTelemetry and W3C Trace Context integration.
    /// Applications with OpenTelemetry enabled can subscribe via AddSource("Probe.Runtime").
    /// </summary>
    public static readonly ActivitySource ActivitySource = new("Probe.Runtime", "0.4.0");

    private static readonly object LifecycleLock = new();
    private static readonly AsyncLocal<InvocationFrame?> CurrentFrameLocal = new();
    private static readonly ConcurrentDictionary<string, bool> ProbeOverrides = new(StringComparer.Ordinal);

    private static volatile bool _initialized;
    private static volatile bool _enabled;
    private static volatile bool _hasOverrides;
    private static volatile bool _allowListMode;
    private static volatile bool _captureExceptions = true;
    private static volatile bool _captureThreadId = true;
    private static volatile bool _enableActivityPropagation = true;

    private static volatile string _sessionId = "default";
    private static string? _outputPath;
    private static string? _statsPath;
    private static string? _collectorPipeName;
    private static string? _manifestPath;
    private static DateTime _startedUtc = DateTime.UtcNow;
    private static int _processId = Environment.ProcessId;

    private static long _invocationSequence;
    private static long _spanSequence;
    private static long _totalRecorded;
    private static long _totalWritten;
    private static long _droppedEvents;
    private static long _writeErrors;

    private static Channel<ProbeEventRecord>? _channel;
    private static Thread? _writerThread;
    private static ProbeIpcClient? _ipcClient;
    private static ProbeDiagnosticsListener? _diagnosticsListener;
    private static Action<ProbeEventRecord>? _inMemorySink;
    private static bool _hooksRegistered;

    internal static InvocationFrame? CurrentFrame
    {
        get => CurrentFrameLocal.Value;
        set => CurrentFrameLocal.Value = value;
    }

    internal static bool CaptureExceptions => _captureExceptions;
    internal static bool CaptureThreadId => _captureThreadId;
    internal static bool EnableActivityPropagation => _enableActivityPropagation;

    public static bool IsEnabled
    {
        get
        {
            EnsureInitialized();
            return _enabled;
        }
    }

    public static bool IsCollectorConnected
    {
        get
        {
            EnsureInitialized();
            return _ipcClient?.IsConnected ?? false;
        }
    }

    public static void EnsureInitialized()
    {
        if (_initialized)
        {
            return;
        }

        lock (LifecycleLock)
        {
            if (_initialized)
            {
                return;
            }

            var options = ReadOptionsFromEnvironment();
            ConfigureInternal(options, inMemorySink: null);
            RegisterProcessHooks();
            _initialized = true;
        }
    }

    public static void Configure(ProbeRuntimeOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        lock (LifecycleLock)
        {
            ShutdownInternal();
            ConfigureInternal(options, inMemorySink: null);
            RegisterProcessHooks();
            _initialized = true;
        }
    }

    internal static void ConfigureInMemoryForTesting(
        ProbeRuntimeOptions options,
        Action<ProbeEventRecord>? onRecord = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        lock (LifecycleLock)
        {
            ShutdownInternal();
            ConfigureInternal(options, inMemorySink: onRecord);
            _initialized = true;
        }
    }

    public static bool IsProbeEnabled(string probeId)
    {
        if (!_initialized)
        {
            EnsureInitialized();
        }

        if (!_enabled)
        {
            return false;
        }

        if (!_hasOverrides && !_allowListMode)
        {
            return true;
        }

        if (ProbeOverrides.TryGetValue(probeId, out var enabled))
        {
            return enabled;
        }

        return !_allowListMode;
    }

    public static void SetGlobalEnabled(bool enabled)
    {
        EnsureInitialized();
        _enabled = enabled;
    }

    internal static void ApplyRemoteRecordingState(bool recording, string? sessionId)
    {
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            _sessionId = sessionId;
        }
        _enabled = recording;
    }

    public static void EnableProbe(string probeId)
    {
        EnsureInitialized();
        ProbeOverrides[probeId] = true;
        _hasOverrides = true;
    }

    public static void EnableProbes(IEnumerable<string> probeIds)
    {
        EnsureInitialized();
        foreach (var id in probeIds)
        {
            ProbeOverrides[id] = true;
            _hasOverrides = true;
        }
    }

    public static void DisableProbe(string probeId)
    {
        EnsureInitialized();
        ProbeOverrides[probeId] = false;
        _hasOverrides = true;
    }

    public static void DisableProbes(IEnumerable<string> probeIds)
    {
        EnsureInitialized();
        foreach (var id in probeIds)
        {
            ProbeOverrides[id] = false;
            _hasOverrides = true;
        }
    }

    public static void ResetProbeOverrides()
    {
        EnsureInitialized();
        ProbeOverrides.Clear();
        _hasOverrides = false;
        _allowListMode = false;
    }

    public static IReadOnlyDictionary<string, bool> GetProbeOverridesSnapshot()
    {
        EnsureInitialized();
        return new Dictionary<string, bool>(ProbeOverrides, StringComparer.Ordinal);
    }

    public static ProbeRuntimeStatsSnapshot GetStats()
    {
        EnsureInitialized();
        var ipc = _ipcClient;
        return new ProbeRuntimeStatsSnapshot(
            _sessionId,
            _processId,
            _enabled,
            Interlocked.Read(ref _totalRecorded),
            Interlocked.Read(ref _totalWritten),
            Interlocked.Read(ref _droppedEvents) + (ipc?.DroppedCount ?? 0),
            Interlocked.Read(ref _writeErrors) + (ipc?.ErrorCount ?? 0),
            _outputPath,
            _collectorPipeName,
            ipc?.IsConnected ?? false);
    }

    public static void FlushAndShutdown()
    {
        lock (LifecycleLock)
        {
            ShutdownInternal();
        }
    }

    internal static long NextInvocationId() => Interlocked.Increment(ref _invocationSequence);

    internal static string NextSpanId()
    {
        var id = Interlocked.Increment(ref _spanSequence);
        return id.ToString("x16", CultureInfo.InvariantCulture);
    }

    internal static string ResolveTraceId(InvocationFrame? parent)
    {
        if (parent is not null)
        {
            return parent.TraceId;
        }

        var activity = Activity.Current;
        if (activity is not null && activity.TraceId != default)
        {
            return activity.TraceId.ToHexString();
        }

        return Guid.NewGuid().ToString("N");
    }

    internal static void Record(in ProbeEventRecord record)
    {
        try
        {
            Interlocked.Increment(ref _totalRecorded);
            var channel = _channel;
            if (channel is null)
            {
                return;
            }

            if (!channel.Writer.TryWrite(record))
            {
                Interlocked.Increment(ref _droppedEvents);
            }
        }
        catch
        {
            Interlocked.Increment(ref _writeErrors);
        }
    }

    private static void ConfigureInternal(ProbeRuntimeOptions options, Action<ProbeEventRecord>? inMemorySink)
    {
        _sessionId = string.IsNullOrWhiteSpace(options.SessionId) ? "default" : options.SessionId;
        _outputPath = options.OutputPath;
        _statsPath = options.StatsPath;
        _collectorPipeName = options.CollectorPipeName;
        _manifestPath = options.ManifestPath;
        _enabled = options.Enabled;
        _captureExceptions = options.CaptureExceptions;
        _captureThreadId = options.CaptureThreadId;
        _enableActivityPropagation = options.EnableActivityPropagation;
        _startedUtc = DateTime.UtcNow;
        _processId = Environment.ProcessId;
        _inMemorySink = inMemorySink;

        ProbeOverrides.Clear();
        _hasOverrides = false;
        _allowListMode = false;

        if (options.InitiallyEnabledProbesOnly is { Count: > 0 })
        {
            _allowListMode = true;
            _hasOverrides = true;
            foreach (var id in options.InitiallyEnabledProbesOnly)
            {
                ProbeOverrides[id] = true;
            }
        }

        if (options.InitiallyDisabledProbes is { Count: > 0 })
        {
            _hasOverrides = true;
            foreach (var id in options.InitiallyDisabledProbes)
            {
                ProbeOverrides[id] = false;
            }
        }

        Interlocked.Exchange(ref _invocationSequence, 0);
        Interlocked.Exchange(ref _spanSequence, 0);
        Interlocked.Exchange(ref _totalRecorded, 0);
        Interlocked.Exchange(ref _totalWritten, 0);
        Interlocked.Exchange(ref _droppedEvents, 0);
        Interlocked.Exchange(ref _writeErrors, 0);
        CurrentFrameLocal.Value = null;

        var capacity = Math.Max(64, options.BufferCapacity);

        if (!string.IsNullOrWhiteSpace(_collectorPipeName))
        {
            _ipcClient = new ProbeIpcClient(_collectorPipeName, _manifestPath, _processId, _startedUtc, capacity);
        }

        if (options.CaptureRuntimeDiagnostics)
        {
            var diagPath = options.DiagnosticsOutputPath;
            if (string.IsNullOrWhiteSpace(diagPath) && !string.IsNullOrWhiteSpace(_outputPath))
            {
                var dir = Path.GetDirectoryName(_outputPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    diagPath = Path.Combine(dir, $"diagnostics-{_processId}.jsonl");
                }
            }
            _diagnosticsListener = new ProbeDiagnosticsListener(_sessionId, _processId, diagPath, _ipcClient);
        }

        if (string.IsNullOrWhiteSpace(_outputPath) && _inMemorySink is null && _ipcClient is null)
        {
            _channel = null;
            _writerThread = null;
            return;
        }

        // Use Wait mode so TryWrite() remains non-blocking and returns false when full,
        // enabling exact dropped-event accounting.
        _channel = Channel.CreateBounded<ProbeEventRecord>(new BoundedChannelOptions(capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });

        var reader = _channel.Reader;
        var outputPath = _outputPath;
        var sink = _inMemorySink;
        var ipcClient = _ipcClient;
        var processId = _processId;

        _writerThread = new Thread(() => WriterLoop(reader, outputPath, sink, ipcClient, processId))
        {
            IsBackground = true,
            Name = "Probe.Runtime.Writer"
        };
        _writerThread.Start();
    }

    private static void ShutdownInternal()
    {
        var channel = _channel;
        var writerThread = _writerThread;
        var ipcClient = _ipcClient;
        var diagListener = _diagnosticsListener;
        _channel = null;
        _writerThread = null;
        _ipcClient = null;
        _diagnosticsListener = null;

        try { diagListener?.Dispose(); } catch { }

        try
        {
            channel?.Writer.TryComplete();
            if (writerThread is not null && writerThread.IsAlive)
            {
                writerThread.Join(TimeSpan.FromSeconds(5));
            }
        }
        catch
        {
            // Never throw during shutdown.
        }

        if (ipcClient is not null)
        {
            try
            {
                var finalStats = new ProbeRuntimeStatsSnapshot(
                    _sessionId,
                    _processId,
                    _enabled,
                    Interlocked.Read(ref _totalRecorded),
                    Interlocked.Read(ref _totalWritten),
                    Interlocked.Read(ref _droppedEvents) + ipcClient.DroppedCount,
                    Interlocked.Read(ref _writeErrors) + ipcClient.ErrorCount,
                    _outputPath,
                    _collectorPipeName,
                    ipcClient.IsConnected);
                ipcClient.SendStatsNow(finalStats);
                ipcClient.FlushAndDispose(TimeSpan.FromSeconds(2));
            }
            catch
            {
                // Fail-safe shutdown.
            }
        }

        WriteStatsFileSafely();
    }

    private static void WriterLoop(
        ChannelReader<ProbeEventRecord> reader,
        string? outputPath,
        Action<ProbeEventRecord>? inMemorySink,
        ProbeIpcClient? ipcClient,
        int processId)
    {
        StreamWriter? writer = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(outputPath))
            {
                var dir = Path.GetDirectoryName(outputPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                var stream = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.Read, 65536);
                writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), 65536);
            }

            var freq = Stopwatch.Frequency;
            var batchCount = 0;

            while (reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
            {
                while (reader.TryRead(out var record))
                {
                    try
                    {
                        inMemorySink?.Invoke(record);

                        string? eventJson = null;
                        if (writer is not null || ipcClient is not null)
                        {
                            eventJson = SerializeEventJson(record, _sessionId, processId, freq);
                        }

                        if (writer is not null && eventJson is not null)
                        {
                            writer.WriteLine(eventJson);
                            batchCount++;
                            if (batchCount >= 256)
                            {
                                writer.Flush();
                                batchCount = 0;
                            }
                        }

                        if (ipcClient is not null && eventJson is not null)
                        {
                            ipcClient.TryEnqueueJsonLine($"{{\"type\":\"event\",\"payload\":{eventJson}}}");
                        }

                        Interlocked.Increment(ref _totalWritten);
                    }
                    catch
                    {
                        Interlocked.Increment(ref _writeErrors);
                    }
                }

                if (writer is not null && batchCount > 0)
                {
                    try
                    {
                        writer.Flush();
                        batchCount = 0;
                    }
                    catch
                    {
                        Interlocked.Increment(ref _writeErrors);
                    }
                }
            }

            writer?.Flush();
        }
        catch
        {
            Interlocked.Increment(ref _writeErrors);
        }
        finally
        {
            try
            {
                writer?.Dispose();
            }
            catch
            {
                // Fail-safe disposal.
            }
        }
    }

    private static string SerializeEventJson(
        in ProbeEventRecord record,
        string sessionId,
        int processId,
        long freq)
    {
        var durationTicks = Math.Max(0L, record.EndTimestamp - record.StartTimestamp);
        var durationMs = durationTicks * 1000.0 / freq;
        var outcomeName = record.Outcome switch
        {
            1 => "faulted",
            2 => "canceled",
            _ => "completed"
        };

        using var ms = new MemoryStream(256);
        using (var json = new Utf8JsonWriter(ms))
        {
            json.WriteStartObject();
            json.WriteString("sessionId", sessionId);
            json.WriteNumber("processId", processId);
            json.WriteString("traceId", record.TraceId);
            json.WriteString("spanId", record.SpanId);
            if (record.ParentSpanId is not null)
            {
                json.WriteString("parentSpanId", record.ParentSpanId);
            }
            json.WriteNumber("invocationId", record.InvocationId);
            if (record.ParentInvocationId.HasValue)
            {
                json.WriteNumber("parentInvocationId", record.ParentInvocationId.Value);
            }
            json.WriteString("probeId", record.ProbeId);
            json.WriteString("eventType", record.EventType);
            json.WriteNumber("startUtcTicks", record.StartUtcTicks);
            json.WriteNumber("startTimestamp", record.StartTimestamp);
            json.WriteNumber("endTimestamp", record.EndTimestamp);
            json.WriteNumber("timestampFrequency", freq);
            json.WriteNumber("durationMs", Math.Round(durationMs, 6));
            json.WriteNumber("threadId", record.ThreadId);
            json.WriteString("outcome", outcomeName);
            if (record.ExceptionType is not null)
            {
                json.WriteString("exceptionType", record.ExceptionType);
            }
            if (record.IterationCount.HasValue)
            {
                json.WriteNumber("iterationCount", record.IterationCount.Value);
            }
            if (record.MaxIterationTicks.HasValue)
            {
                var maxIterMs = Math.Max(0L, record.MaxIterationTicks.Value) * 1000.0 / freq;
                json.WriteNumber("maxIterationMs", Math.Round(maxIterMs, 6));
            }
            if (record.ObservedValue.HasValue)
            {
                json.WriteNumber("observedValue", record.ObservedValue.Value);
            }
            if (record.ObservedValueKind is not null)
            {
                json.WriteString("observedValueKind", record.ObservedValueKind);
            }
            json.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private static void WriteStatsFileSafely()
    {
        if (string.IsNullOrWhiteSpace(_statsPath))
        {
            return;
        }

        try
        {
            var dir = Path.GetDirectoryName(_statsPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            using var stream = new FileStream(_statsPath, FileMode.Create, FileAccess.Write, FileShare.Read);
            using var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
            json.WriteStartObject();
            json.WriteString("sessionId", _sessionId);
            json.WriteNumber("processId", _processId);
            json.WriteNumber("totalRecorded", Interlocked.Read(ref _totalRecorded));
            json.WriteNumber("totalWritten", Interlocked.Read(ref _totalWritten));
            json.WriteNumber("droppedEvents", Interlocked.Read(ref _droppedEvents));
            json.WriteNumber("writeErrors", Interlocked.Read(ref _writeErrors));
            json.WriteNumber("timestampFrequency", Stopwatch.Frequency);
            json.WriteString("startedUtc", _startedUtc.ToString("O"));
            json.WriteString("flushedUtc", DateTime.UtcNow.ToString("O"));
            json.WriteEndObject();
        }
        catch
        {
            // Never throw on stats persistence.
        }
    }

    private static void RegisterProcessHooks()
    {
        if (_hooksRegistered)
        {
            return;
        }

        _hooksRegistered = true;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => FlushAndShutdown();
        AssemblyLoadContext.Default.Unloading += _ => FlushAndShutdown();
    }

    private static ProbeRuntimeOptions ReadOptionsFromEnvironment()
    {
        var outputPath = Environment.GetEnvironmentVariable("PROBE_OUTPUT_PATH");
        var statsPath = Environment.GetEnvironmentVariable("PROBE_STATS_PATH");
        var collectorPipe = Environment.GetEnvironmentVariable("PROBE_COLLECTOR_PIPE");
        var manifestPath = Environment.GetEnvironmentVariable("PROBE_MANIFEST_PATH");
        var sessionId = Environment.GetEnvironmentVariable("PROBE_SESSION_ID") ?? "default";
        var enabledEnv = Environment.GetEnvironmentVariable("PROBE_ENABLED");

        var enabled = enabledEnv is not null
            ? enabledEnv.Equals("1", StringComparison.OrdinalIgnoreCase) ||
              enabledEnv.Equals("true", StringComparison.OrdinalIgnoreCase)
            : !string.IsNullOrWhiteSpace(outputPath) || !string.IsNullOrWhiteSpace(collectorPipe);

        if (string.IsNullOrWhiteSpace(statsPath) && !string.IsNullOrWhiteSpace(outputPath))
        {
            var dir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(dir))
            {
                statsPath = Path.Combine(dir, $"stats-{Environment.ProcessId}.json");
            }
        }

        var capacity = 65536;
        if (int.TryParse(Environment.GetEnvironmentVariable("PROBE_BUFFER_CAPACITY"), out var parsedCap) && parsedCap >= 64)
        {
            capacity = parsedCap;
        }

        var captureExceptions = ParseBoolEnv("PROBE_CAPTURE_EXCEPTIONS", defaultValue: true);
        var captureThreadId = ParseBoolEnv("PROBE_CAPTURE_THREAD_ID", defaultValue: true);
        var enableActivityPropagation = ParseBoolEnv("PROBE_ACTIVITY_PROPAGATION", defaultValue: true);
        var captureDiagnostics = ParseBoolEnv("PROBE_CAPTURE_DIAGNOSTICS", defaultValue: false);
        var diagOutputPath = Environment.GetEnvironmentVariable("PROBE_DIAGNOSTICS_PATH");

        var disabledList = SplitCsvEnv("PROBE_DISABLED_PROBES");
        var enabledOnlyList = SplitCsvEnv("PROBE_ENABLED_PROBES");

        return new ProbeRuntimeOptions
        {
            SessionId = sessionId,
            OutputPath = outputPath,
            StatsPath = statsPath,
            DiagnosticsOutputPath = diagOutputPath,
            CollectorPipeName = collectorPipe,
            ManifestPath = manifestPath,
            Enabled = enabled,
            BufferCapacity = capacity,
            CaptureExceptions = captureExceptions,
            CaptureThreadId = captureThreadId,
            EnableActivityPropagation = enableActivityPropagation,
            CaptureRuntimeDiagnostics = captureDiagnostics,
            InitiallyDisabledProbes = disabledList,
            InitiallyEnabledProbesOnly = enabledOnlyList
        };
    }

    private static bool ParseBoolEnv(string name, bool defaultValue)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return defaultValue;
        }

        return raw.Equals("1", StringComparison.OrdinalIgnoreCase) ||
               raw.Equals("true", StringComparison.OrdinalIgnoreCase);
    }

    private static string[]? SplitCsvEnv(string name)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }
}
