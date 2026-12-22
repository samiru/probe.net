using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace Probe.Runtime;

/// <summary>
/// Background user-scoped named pipe client that streams runtime telemetry to a local
/// Probe.Collector server and receives live recording/probe-toggle control commands.
/// All operations are fail-safe and non-blocking for target application threads.
/// </summary>
internal sealed class ProbeIpcClient : IDisposable
{
    private readonly string _pipeName;
    private readonly string? _manifestPath;
    private readonly int _processId;
    private readonly string _processName;
    private readonly DateTime _startedUtc;
    private readonly Channel<string> _outbound;
    private readonly CancellationTokenSource _cts = new();
    private readonly ManualResetEventSlim _initialHandshake = new(false);
    private readonly Task _runnerTask;

    private volatile bool _isConnected;
    private volatile bool _disposed;
    private long _ipcDropped;
    private long _ipcErrors;

    public ProbeIpcClient(
        string pipeName,
        string? manifestPath,
        int processId,
        DateTime startedUtc,
        int bufferCapacity)
    {
        _pipeName = pipeName;
        _manifestPath = manifestPath;
        _processId = processId;
        _processName = GetProcessNameSafely();
        _startedUtc = startedUtc;

        _outbound = Channel.CreateBounded<string>(new BoundedChannelOptions(Math.Max(256, bufferCapacity))
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });

        _runnerTask = Task.Run(RunConnectionLoopAsync);
        // Brief non-throwing startup sync so short-lived processes receive initial recording
        // and disabled-probe filters before entering their first instrumented method.
        _initialHandshake.Wait(TimeSpan.FromMilliseconds(250));
    }

    public bool IsConnected => _isConnected;
    public string PipeName => _pipeName;
    public long DroppedCount => Interlocked.Read(ref _ipcDropped);
    public long ErrorCount => Interlocked.Read(ref _ipcErrors);

    public bool TryEnqueueJsonLine(string line)
    {
        if (_disposed)
        {
            return false;
        }

        if (!_outbound.Writer.TryWrite(line))
        {
            Interlocked.Increment(ref _ipcDropped);
            return false;
        }

        return true;
    }

    public void SendStatsNow(ProbeRuntimeStatsSnapshot stats)
    {
        var line = BuildStatsMessage(stats);
        TryEnqueueJsonLine(line);
    }

    public void FlushAndDispose(TimeSpan timeout)
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            _outbound.Writer.TryComplete();
            // Give writer a brief window to drain queued messages if connected
            if (_isConnected)
            {
                var drainDeadline = DateTime.UtcNow + TimeSpan.FromMilliseconds(Math.Min(1500, timeout.TotalMilliseconds));
                while (_isConnected && _outbound.Reader.Count > 0 && DateTime.UtcNow < drainDeadline)
                {
                    Thread.Sleep(15);
                }
            }

            _cts.Cancel();
            _runnerTask.Wait(timeout);
        }
        catch
        {
            // Never throw during shutdown.
        }
        finally
        {
            _isConnected = false;
            _cts.Dispose();
            _initialHandshake.Dispose();
        }
    }

    public void Dispose() => FlushAndDispose(TimeSpan.FromSeconds(2));

    private async Task RunConnectionLoopAsync()
    {
        var backoffMs = 50;

        while (!_cts.IsCancellationRequested)
        {
            NamedPipeClientStream? pipe = null;
            try
            {
                pipe = new NamedPipeClientStream(
                    serverName: ".",
                    pipeName: _pipeName,
                    direction: PipeDirection.InOut,
                    options: PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                await pipe.ConnectAsync(1000, _cts.Token).ConfigureAwait(false);
                _isConnected = true;
                backoffMs = 50;

                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 16384, leaveOpen: true)
                {
                    AutoFlush = true
                };
                using var reader = new StreamReader(pipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, 8192, leaveOpen: true);

                var writeLock = new SemaphoreSlim(1, 1);

                // Send hello handshake immediately
                await WriteLineLockedAsync(writer, writeLock, BuildHelloMessage(), _cts.Token).ConfigureAwait(false);

                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                var readTask = ReadControlCommandsAsync(reader, writer, writeLock, linkedCts.Token);
                var writeTask = PumpOutboundAsync(writer, writeLock, linkedCts.Token);

                await Task.WhenAny(readTask, writeTask).ConfigureAwait(false);
                linkedCts.Cancel();

                try
                {
                    await Task.WhenAll(readTask, writeTask).ConfigureAwait(false);
                }
                catch
                {
                    // Expected on disconnect/cancellation.
                }

                writeLock.Dispose();
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                Interlocked.Increment(ref _ipcErrors);
            }
            finally
            {
                _isConnected = false;
                try { pipe?.Dispose(); } catch { }
            }

            if (_cts.IsCancellationRequested)
            {
                break;
            }

            try
            {
                await Task.Delay(backoffMs, _cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            backoffMs = Math.Min(1000, backoffMs * 2);
        }
    }

    private async Task PumpOutboundAsync(StreamWriter writer, SemaphoreSlim writeLock, CancellationToken ct)
    {
        while (await _outbound.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
        {
            while (_outbound.Reader.TryRead(out var line))
            {
                await WriteLineLockedAsync(writer, writeLock, line, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task ReadControlCommandsAsync(
        StreamReader reader,
        StreamWriter writer,
        SemaphoreSlim writeLock,
        CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null)
            {
                // Server closed connection
                return;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            string? ackLine = null;
            try
            {
                ackLine = HandleControlCommand(line, _initialHandshake);
            }
            catch
            {
                Interlocked.Increment(ref _ipcErrors);
            }

            if (ackLine is not null)
            {
                await WriteLineLockedAsync(writer, writeLock, ackLine, ct).ConfigureAwait(false);
            }
        }
    }

    private static string? HandleControlCommand(string jsonLine, ManualResetEventSlim initialHandshake)
    {
        using var doc = JsonDocument.Parse(jsonLine);
        var root = doc.RootElement;
        if (!root.TryGetProperty("type", out var typeProp))
        {
            return null;
        }

        var type = typeProp.GetString();
        var requestId = root.TryGetProperty("requestId", out var reqProp) ? reqProp.GetString() : null;

        switch (type)
        {
            case "hello_ack":
            {
                var recording = root.TryGetProperty("recording", out var recProp) && recProp.GetBoolean();
                var sessionId = root.TryGetProperty("sessionId", out var sidProp) ? sidProp.GetString() : null;
                ProbeRuntime.ResetProbeOverrides();
                if (root.TryGetProperty("disabledProbes", out var disProp) && disProp.ValueKind == JsonValueKind.Array)
                {
                    var ids = new List<string>();
                    foreach (var elem in disProp.EnumerateArray())
                    {
                        var id = elem.GetString();
                        if (!string.IsNullOrWhiteSpace(id))
                        {
                            ids.Add(id);
                        }
                    }
                    if (ids.Count > 0)
                    {
                        ProbeRuntime.DisableProbes(ids);
                    }
                }
                ProbeRuntime.ApplyRemoteRecordingState(recording, sessionId);
                try { initialHandshake.Set(); } catch { }
                return null;
            }
            case "set_recording":
            {
                var recording = root.TryGetProperty("recording", out var recProp) && recProp.GetBoolean();
                var sessionId = root.TryGetProperty("sessionId", out var sidProp) ? sidProp.GetString() : null;
                ProbeRuntime.ApplyRemoteRecordingState(recording, sessionId);
                return BuildAckMessage(requestId, ok: true, recording ? "recording" : "paused");
            }
            case "set_probes":
            {
                var action = root.TryGetProperty("action", out var actProp) ? actProp.GetString() : null;
                var ids = new List<string>();
                if (root.TryGetProperty("probeIds", out var idsProp) && idsProp.ValueKind == JsonValueKind.Array)
                {
                    foreach (var elem in idsProp.EnumerateArray())
                    {
                        var id = elem.GetString();
                        if (!string.IsNullOrWhiteSpace(id))
                        {
                            ids.Add(id);
                        }
                    }
                }

                if (string.Equals(action, "enable", StringComparison.OrdinalIgnoreCase))
                {
                    ProbeRuntime.EnableProbes(ids);
                }
                else if (string.Equals(action, "disable", StringComparison.OrdinalIgnoreCase))
                {
                    ProbeRuntime.DisableProbes(ids);
                }
                else if (string.Equals(action, "reset", StringComparison.OrdinalIgnoreCase))
                {
                    ProbeRuntime.ResetProbeOverrides();
                }

                return BuildAckMessage(requestId, ok: true, $"applied:{action}");
            }
            case "flush_stats":
            {
                var stats = ProbeRuntime.GetStats();
                return BuildStatsMessage(stats, requestId);
            }
            default:
                return null;
        }
    }

    private string BuildHelloMessage()
    {
        var stats = ProbeRuntime.GetStats();
        using var ms = new MemoryStream(256);
        using (var json = new Utf8JsonWriter(ms))
        {
            json.WriteStartObject();
            json.WriteString("type", "hello");
            json.WriteNumber("processId", _processId);
            json.WriteString("processName", _processName);
            json.WriteString("machineName", Environment.MachineName);
            json.WriteString("sessionId", stats.SessionId);
            if (!string.IsNullOrWhiteSpace(_manifestPath))
            {
                json.WriteString("manifestPath", _manifestPath);
            }
            json.WriteBoolean("isRecording", stats.IsEnabled);
            json.WriteNumber("timestampFrequency", Stopwatch.Frequency);
            json.WriteString("startedUtc", _startedUtc.ToString("O"));
            json.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private static string BuildStatsMessage(ProbeRuntimeStatsSnapshot stats, string? requestId = null)
    {
        using var ms = new MemoryStream(256);
        using (var json = new Utf8JsonWriter(ms))
        {
            json.WriteStartObject();
            json.WriteString("type", "stats");
            if (requestId is not null)
            {
                json.WriteString("requestId", requestId);
            }
            json.WriteString("sessionId", stats.SessionId);
            json.WriteNumber("processId", stats.ProcessId);
            json.WriteBoolean("isRecording", stats.IsEnabled);
            json.WriteNumber("totalRecorded", stats.TotalRecorded);
            json.WriteNumber("totalWritten", stats.TotalWritten);
            json.WriteNumber("droppedEvents", stats.DroppedEvents);
            json.WriteNumber("writeErrors", stats.WriteErrors);
            json.WriteNumber("timestampFrequency", Stopwatch.Frequency);
            json.WriteString("flushedUtc", DateTime.UtcNow.ToString("O"));
            json.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private static string BuildAckMessage(string? requestId, bool ok, string message)
    {
        using var ms = new MemoryStream(128);
        using (var json = new Utf8JsonWriter(ms))
        {
            json.WriteStartObject();
            json.WriteString("type", "ack");
            if (requestId is not null)
            {
                json.WriteString("requestId", requestId);
            }
            json.WriteBoolean("ok", ok);
            json.WriteString("message", message);
            json.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private static async Task WriteLineLockedAsync(StreamWriter writer, SemaphoreSlim writeLock, string line, CancellationToken ct)
    {
        await writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await writer.WriteLineAsync(line.AsMemory(), ct).ConfigureAwait(false);
            await writer.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            writeLock.Release();
        }
    }

    private static string GetProcessNameSafely()
    {
        try
        {
            using var proc = Process.GetCurrentProcess();
            return proc.ProcessName;
        }
        catch
        {
            return "unknown";
        }
    }
}
