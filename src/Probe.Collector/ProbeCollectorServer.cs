using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Probe.Core.Collector;
using Probe.Core.Json;
using Probe.Core.Manifest;
using Probe.Core.Planning;
using Probe.Core.Telemetry;

namespace Probe.Collector;

/// <summary>
/// Local multi-process telemetry collector using user-scoped named pipes
/// (PipeOptions.CurrentUserOnly). Accepts concurrent instrumented target processes
/// on the runtime pipe and CLI control commands on the control pipe.
/// </summary>
public sealed class ProbeCollectorServer : IAsyncDisposable
{
    private readonly SessionStore _sessionStore;
    private readonly string _pipePrefix;
    private readonly string _controlPipeName;
    private readonly string _runtimePipeName;
    private readonly DateTime _startedUtc = DateTime.UtcNow;

    private readonly object _stateLock = new();
    private readonly ConcurrentDictionary<string, RuntimeConnection> _connections = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ProbeMetadata> _knownProbes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _disabledProbes = new(StringComparer.Ordinal);
    private readonly Dictionary<int, StreamWriter> _processEventWriters = new();

    private CancellationTokenSource? _cts;
    private Task? _controlLoopTask;
    private Task? _runtimeLoopTask;
    private readonly TaskCompletionSource _shutdownSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private string _state = "idle"; // idle | recording | paused | stopped
    private SessionMetadata? _activeSession;
    private string? _activeSessionDir;
    private long _totalEventsReceived;
    private int _markerSequence;
    private int _requestSequence;

    public ProbeCollectorServer(SessionStore sessionStore, string? pipePrefix = null)
    {
        _sessionStore = sessionStore;
        _pipePrefix = string.IsNullOrWhiteSpace(pipePrefix) ? ProbePipeNaming.GetDefaultPipePrefix() : pipePrefix.Trim();
        _controlPipeName = ProbePipeNaming.GetControlPipeName(_pipePrefix);
        _runtimePipeName = ProbePipeNaming.GetRuntimePipeName(_pipePrefix);
    }

    public string PipePrefix => _pipePrefix;
    public string ControlPipeName => _controlPipeName;
    public string RuntimePipeName => _runtimePipeName;
    public Task ShutdownRequested => _shutdownSignal.Task;

    public void Start()
    {
        if (_cts is not null)
        {
            throw new InvalidOperationException("Collector server is already started.");
        }

        _cts = new CancellationTokenSource();
        _controlLoopTask = Task.Run(() => ControlAcceptLoopAsync(_cts.Token));
        _runtimeLoopTask = Task.Run(() => RuntimeAcceptLoopAsync(_cts.Token));
    }

    public void LoadManifest(string manifestPath)
    {
        if (!File.Exists(manifestPath))
        {
            return;
        }

        var manifest = JsonSerializer.Deserialize<ProbeManifest>(File.ReadAllText(manifestPath), ProbeJson.Pretty);
        if (manifest is null)
        {
            return;
        }

        MergeManifest(manifest);
    }

    public async Task<CollectorControlResponse> ExecuteControlRequestAsync(
        CollectorControlRequest req,
        CancellationToken ct = default)
    {
        var cmd = (req.Command ?? string.Empty).Trim().ToLowerInvariant();
        return cmd switch
        {
            "status" => BuildStatusResponse(),
            "start" => await HandleStartAsync(req, ct).ConfigureAwait(false),
            "stop" => await HandleStopAsync(req, ct).ConfigureAwait(false),
            "pause" => await HandlePauseAsync(ct).ConfigureAwait(false),
            "resume" => await HandleResumeAsync(ct).ConfigureAwait(false),
            "clear" => HandleClear(),
            "mark" => HandleMark(req),
            "processes" => new CollectorControlResponse
            {
                Ok = true,
                Processes = BuildProcessList(),
                Status = BuildStatusSnapshot()
            },
            "probes.list" => HandleProbesList(req),
            "probes.enable" => await HandleProbesToggleAsync(req, enable: true, ct).ConfigureAwait(false),
            "probes.disable" => await HandleProbesToggleAsync(req, enable: false, ct).ConfigureAwait(false),
            "probes.reset" => await HandleProbesResetAsync(ct).ConfigureAwait(false),
            "shutdown" => await HandleStopAsync(new CollectorControlRequest { Command = "stop", ShutdownServer = true }, ct).ConfigureAwait(false),
            _ => new CollectorControlResponse { Ok = false, Message = $"Unknown collector command '{req.Command}'." }
        };
    }

    public async ValueTask DisposeAsync()
    {
        if (_cts is not null)
        {
            try
            {
                _cts.Cancel();
            }
            catch { }

            var tasks = new List<Task>();
            if (_controlLoopTask is not null) tasks.Add(_controlLoopTask);
            if (_runtimeLoopTask is not null) tasks.Add(_runtimeLoopTask);
            try
            {
                await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch { }

            _cts.Dispose();
            _cts = null;
        }

        foreach (var conn in _connections.Values)
        {
            conn.Dispose();
        }
        _connections.Clear();

        CloseAllWriters();
        _shutdownSignal.TrySetResult();
    }

    private async Task ControlAcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = new NamedPipeServerStream(
                    _controlPipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);

                var accepted = server;
                server = null;
                _ = Task.Run(() => HandleControlConnectionAsync(accepted, ct), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                try { server?.Dispose(); } catch { }
                await Task.Delay(50, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task HandleControlConnectionAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        using (pipe)
        {
            try
            {
                using var reader = new StreamReader(pipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, 4096, leaveOpen: true);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true };

                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(line))
                {
                    return;
                }

                var req = JsonSerializer.Deserialize<CollectorControlRequest>(line, ProbeJson.Compact);
                var resp = req is null
                    ? new CollectorControlResponse { Ok = false, Message = "Invalid control request JSON." }
                    : await ExecuteControlRequestAsync(req, ct).ConfigureAwait(false);

                var respJson = JsonSerializer.Serialize(resp, ProbeJson.Compact);
                await writer.WriteLineAsync(respJson.AsMemory(), ct).ConfigureAwait(false);
                await writer.FlushAsync(ct).ConfigureAwait(false);

                if (req is { ShutdownServer: true } || string.Equals(req?.Command, "shutdown", StringComparison.OrdinalIgnoreCase))
                {
                    _shutdownSignal.TrySetResult();
                }
            }
            catch
            {
                // Ignore transient client disconnect.
            }
        }
    }

    private async Task RuntimeAcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = new NamedPipeServerStream(
                    _runtimePipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);

                var accepted = server;
                server = null;
                _ = Task.Run(() => HandleRuntimeConnectionAsync(accepted, ct), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                try { server?.Dispose(); } catch { }
                await Task.Delay(50, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task HandleRuntimeConnectionAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        var connId = Guid.NewGuid().ToString("N");
        var conn = new RuntimeConnection(connId, pipe);
        _connections[connId] = conn;

        try
        {
            using var reader = new StreamReader(pipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, 16384, leaveOpen: true);

            while (!ct.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                await ProcessRuntimeMessageAsync(conn, line, ct).ConfigureAwait(false);
            }
        }
        catch
        {
            // Process disconnected.
        }
        finally
        {
            conn.MarkDisconnected();
            conn.Dispose();
        }
    }

    private async Task ProcessRuntimeMessageAsync(RuntimeConnection conn, string line, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement;
        if (!root.TryGetProperty("type", out var typeProp))
        {
            return;
        }

        var type = typeProp.GetString();
        switch (type)
        {
            case "hello":
            {
                var pid = root.TryGetProperty("processId", out var p) ? p.GetInt32() : 0;
                var procName = root.TryGetProperty("processName", out var n) ? n.GetString() ?? "unknown" : "unknown";
                var machine = root.TryGetProperty("machineName", out var m) ? m.GetString() ?? Environment.MachineName : Environment.MachineName;
                var manifestPath = root.TryGetProperty("manifestPath", out var mp) ? mp.GetString() : null;
                var isRec = root.TryGetProperty("isRecording", out var r) && r.GetBoolean();

                conn.UpdateHello(pid, procName, machine, manifestPath, isRec);

                if (!string.IsNullOrWhiteSpace(manifestPath) && File.Exists(manifestPath))
                {
                    LoadManifest(manifestPath);
                }

                // Register PID in active session metadata if recording
                string? activeSessionId;
                bool shouldRecord;
                List<string> disabledSnapshot;
                lock (_stateLock)
                {
                    activeSessionId = _activeSession?.SessionId;
                    shouldRecord = _state == "recording";
                    disabledSnapshot = _disabledProbes.ToList();
                    if (_activeSession is not null && pid > 0 && !_activeSession.ProcessIds.Contains(pid))
                    {
                        _activeSession.ProcessIds.Add(pid);
                        _sessionStore.SaveMetadata(_activeSession);
                    }
                }

                // Sync current recording & probe state atomically via hello_ack
                var helloAck = JsonSerializer.Serialize(new
                {
                    type = "hello_ack",
                    recording = shouldRecord,
                    sessionId = activeSessionId,
                    disabledProbes = disabledSnapshot
                }, ProbeJson.Compact);
                await conn.SendRawLineAsync(helloAck, ct).ConfigureAwait(false);
                break;
            }
            case "event":
            {
                if (!root.TryGetProperty("payload", out var payload))
                {
                    return;
                }

                var rawEventJson = payload.GetRawText();
                var pid = conn.ProcessId;
                if (pid <= 0 && payload.TryGetProperty("processId", out var ep))
                {
                    pid = ep.GetInt32();
                }

                conn.IncrementEventCount();

                lock (_stateLock)
                {
                    if (_state != "recording" || _activeSessionDir is null)
                    {
                        return;
                    }

                    var writer = GetOrCreateEventWriterLocked(pid);
                    writer.WriteLine(rawEventJson);
                    writer.Flush();
                    _totalEventsReceived++;
                }
                break;
            }
            case "diagnostics":
            {
                if (!root.TryGetProperty("payload", out var payload))
                {
                    return;
                }

                var rawDiagJson = payload.GetRawText();
                var pid = conn.ProcessId;
                lock (_stateLock)
                {
                    if (_activeSessionDir is null)
                    {
                        return;
                    }
                    var diagPath = Path.Combine(_activeSessionDir, $"diagnostics-{pid}.jsonl");
                    File.AppendAllText(diagPath, rawDiagJson + Environment.NewLine);
                }
                break;
            }
            case "stats":
            {
                var dropped = root.TryGetProperty("droppedEvents", out var d) ? d.GetInt64() : 0;
                var recorded = root.TryGetProperty("totalRecorded", out var rec) ? rec.GetInt64() : 0;
                var written = root.TryGetProperty("totalWritten", out var wr) ? wr.GetInt64() : 0;
                var writeErrors = root.TryGetProperty("writeErrors", out var we) ? we.GetInt64() : 0;
                var freq = root.TryGetProperty("timestampFrequency", out var fr) ? fr.GetInt64() : 10_000_000L;
                var pid = root.TryGetProperty("processId", out var p) ? p.GetInt32() : conn.ProcessId;
                var isRec = root.TryGetProperty("isRecording", out var r) && r.GetBoolean();
                var reqId = root.TryGetProperty("requestId", out var rq) ? rq.GetString() : null;

                conn.UpdateStats(dropped, isRec);

                lock (_stateLock)
                {
                    if (_activeSessionDir is not null && _activeSession is not null)
                    {
                        var statsObj = new RuntimeProcessStats
                        {
                            SessionId = _activeSession.SessionId,
                            ProcessId = pid,
                            TotalRecorded = recorded,
                            TotalWritten = written,
                            DroppedEvents = dropped,
                            WriteErrors = writeErrors,
                            TimestampFrequency = freq,
                            StartedUtc = conn.ConnectedUtc,
                            FlushedUtc = DateTime.UtcNow
                        };
                        var statsPath = Path.Combine(_activeSessionDir, $"stats-{pid}.json");
                        File.WriteAllText(statsPath, JsonSerializer.Serialize(statsObj, ProbeJson.Pretty));
                    }
                }

                if (reqId is not null)
                {
                    conn.CompleteAck(reqId);
                }
                break;
            }
            case "ack":
            {
                var reqId = root.TryGetProperty("requestId", out var rq) ? rq.GetString() : null;
                if (reqId is not null)
                {
                    conn.CompleteAck(reqId);
                }
                break;
            }
        }
    }

    private async Task<CollectorControlResponse> HandleStartAsync(CollectorControlRequest req, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(req.ManifestPath) && File.Exists(req.ManifestPath))
        {
            LoadManifest(req.ManifestPath);
        }
        else if (!string.IsNullOrWhiteSpace(req.WorkspacePath))
        {
            var wsManifest = Path.Combine(Path.GetFullPath(req.WorkspacePath), "probe-manifest.json");
            if (File.Exists(wsManifest))
            {
                LoadManifest(wsManifest);
            }
        }

        string sessionId;
        lock (_stateLock)
        {
            CloseAllWritersLocked();

            var sessionName = string.IsNullOrWhiteSpace(req.SessionName) ? "live" : req.SessionName.Trim();
            var manifestPath = ResolveManifestPath(req);
            _activeSession = _sessionStore.CreateSession(
                sessionName,
                req.WorkspacePath ?? string.Empty,
                manifestPath,
                targetProject: null,
                targetAssemblyPath: null,
                scenario: req.Scenario);

            _activeSessionDir = _sessionStore.GetSessionDirectory(_activeSession.SessionId);
            _totalEventsReceived = 0;
            _markerSequence = 0;
            _state = "recording";

            // Persist merged known probes into the session manifest
            PersistMergedManifestLocked();

            foreach (var c in _connections.Values.Where(c => c.IsConnected && c.ProcessId > 0))
            {
                if (!_activeSession.ProcessIds.Contains(c.ProcessId))
                {
                    _activeSession.ProcessIds.Add(c.ProcessId);
                }
            }
            _sessionStore.SaveMetadata(_activeSession);
            sessionId = _activeSession.SessionId;
        }

        var notified = await BroadcastSetRecordingAsync(true, sessionId, ct).ConfigureAwait(false);
        return new CollectorControlResponse
        {
            Ok = true,
            Message = $"Recording started for session '{sessionId}' on pipe '{_pipePrefix}' (control='{_controlPipeName}', runtime='{_runtimePipeName}').",
            NotifiedProcesses = notified,
            Status = BuildStatusSnapshot()
        };
    }

    private async Task<CollectorControlResponse> HandlePauseAsync(CancellationToken ct)
    {
        lock (_stateLock)
        {
            if (_activeSession is null)
            {
                return new CollectorControlResponse { Ok = false, Message = "No active recording session." };
            }

            _state = "paused";
            FlushAllWritersLocked();
        }

        var notified = await BroadcastSetRecordingAsync(false, null, ct).ConfigureAwait(false);
        return new CollectorControlResponse
        {
            Ok = true,
            Message = "Recording paused.",
            NotifiedProcesses = notified,
            Status = BuildStatusSnapshot()
        };
    }

    private async Task<CollectorControlResponse> HandleResumeAsync(CancellationToken ct)
    {
        string sessionId;
        lock (_stateLock)
        {
            if (_activeSession is null)
            {
                return new CollectorControlResponse { Ok = false, Message = "No active session to resume. Run 'probe collect start' first." };
            }

            _state = "recording";
            sessionId = _activeSession.SessionId;
        }

        var notified = await BroadcastSetRecordingAsync(true, sessionId, ct).ConfigureAwait(false);
        return new CollectorControlResponse
        {
            Ok = true,
            Message = $"Recording resumed for session '{sessionId}'.",
            NotifiedProcesses = notified,
            Status = BuildStatusSnapshot()
        };
    }

    private async Task<CollectorControlResponse> HandleStopAsync(CollectorControlRequest req, CancellationToken ct)
    {
        var notified = await BroadcastSetRecordingAsync(false, null, ct).ConfigureAwait(false);
        await BroadcastFlushStatsAsync(ct).ConfigureAwait(false);

        lock (_stateLock)
        {
            CloseAllWritersLocked();
            if (_activeSession is not null)
            {
                _activeSession.CompletedUtc = DateTime.UtcNow;
                _activeSession.Status = "completed";
                _sessionStore.SaveMetadata(_activeSession);
            }
            _state = "stopped";
        }

        return new CollectorControlResponse
        {
            Ok = true,
            Message = req.ShutdownServer ? "Recording stopped; collector shutting down." : "Recording stopped.",
            NotifiedProcesses = notified,
            Status = BuildStatusSnapshot()
        };
    }

    private CollectorControlResponse HandleClear()
    {
        lock (_stateLock)
        {
            if (_activeSessionDir is null)
            {
                return new CollectorControlResponse { Ok = false, Message = "No active session to clear." };
            }

            CloseAllWritersLocked();

            foreach (var f in Directory.EnumerateFiles(_activeSessionDir, "events*.jsonl"))
            {
                File.Delete(f);
            }
            foreach (var f in Directory.EnumerateFiles(_activeSessionDir, "stats*.json"))
            {
                File.Delete(f);
            }
            var markersFile = Path.Combine(_activeSessionDir, "markers.jsonl");
            if (File.Exists(markersFile))
            {
                File.Delete(markersFile);
            }

            _totalEventsReceived = 0;
            _markerSequence = 0;
        }

        return new CollectorControlResponse
        {
            Ok = true,
            Message = "Cleared measurements and scenario markers for the active session.",
            Status = BuildStatusSnapshot()
        };
    }

    private CollectorControlResponse HandleMark(CollectorControlRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.MarkerName))
        {
            return new CollectorControlResponse { Ok = false, Message = "Marker name is required (--name)." };
        }

        ScenarioMarker marker;
        lock (_stateLock)
        {
            if (_activeSession is null || _activeSessionDir is null)
            {
                return new CollectorControlResponse { Ok = false, Message = "No active session. Run 'probe collect start' first." };
            }

            _markerSequence++;
            var now = DateTime.UtcNow;
            marker = new ScenarioMarker
            {
                MarkerId = $"m-{_markerSequence:D4}",
                SessionId = _activeSession.SessionId,
                Name = req.MarkerName.Trim(),
                Phase = string.IsNullOrWhiteSpace(req.MarkerPhase) ? "point" : req.MarkerPhase.Trim().ToLowerInvariant(),
                TimestampUtc = now,
                TimestampUtcTicks = now.Ticks,
                Details = req.MarkerDetails
            };

            var markersPath = Path.Combine(_activeSessionDir, "markers.jsonl");
            File.AppendAllText(markersPath, JsonSerializer.Serialize(marker, ProbeJson.Compact) + Environment.NewLine);
        }

        return new CollectorControlResponse
        {
            Ok = true,
            Message = $"Recorded marker '{marker.Name}' ({marker.Phase}).",
            Marker = marker,
            Status = BuildStatusSnapshot()
        };
    }

    private CollectorControlResponse HandleProbesList(CollectorControlRequest req)
    {
        List<RuntimeProbeState> probes;
        lock (_stateLock)
        {
            probes = _knownProbes.Values
                .Where(p => MatchesProbeFilter(p, req))
                .OrderBy(p => p.ProbeId, StringComparer.Ordinal)
                .Select(p => new RuntimeProbeState
                {
                    ProbeId = p.ProbeId,
                    ProbeKind = p.ProbeKind,
                    Project = p.Project,
                    Namespace = p.Namespace,
                    Type = p.Type,
                    Method = p.Method,
                    Symbol = p.SymbolDisplay,
                    Signature = p.Signature,
                    File = p.RelativeFilePath,
                    Line = p.StartLine,
                    Enabled = !_disabledProbes.Contains(p.ProbeId)
                })
                .ToList();
        }

        return new CollectorControlResponse
        {
            Ok = true,
            Probes = probes,
            Status = BuildStatusSnapshot()
        };
    }

    private async Task<CollectorControlResponse> HandleProbesToggleAsync(
        CollectorControlRequest req,
        bool enable,
        CancellationToken ct)
    {
        List<string> matchedIds;
        lock (_stateLock)
        {
            var hasFilter = !string.IsNullOrWhiteSpace(req.ProbeId) ||
                            !string.IsNullOrWhiteSpace(req.MethodPattern) ||
                            !string.IsNullOrWhiteSpace(req.TypePattern) ||
                            !string.IsNullOrWhiteSpace(req.NamespacePattern) ||
                            !string.IsNullOrWhiteSpace(req.ProjectPattern);

            if (!hasFilter)
            {
                return new CollectorControlResponse
                {
                    Ok = false,
                    Message = "Specify at least one selector: --id, --method, --type, --namespace, or --project."
                };
            }

            matchedIds = _knownProbes.Values
                .Where(p => MatchesProbeFilter(p, req))
                .Select(p => p.ProbeId)
                .ToList();

            // Allow direct --id toggling even if a manifest has not been loaded yet
            if (matchedIds.Count == 0 && !string.IsNullOrWhiteSpace(req.ProbeId) &&
                !req.ProbeId.Contains('*') && !req.ProbeId.Contains('?'))
            {
                matchedIds.Add(req.ProbeId);
            }

            foreach (var id in matchedIds)
            {
                if (enable)
                {
                    _disabledProbes.Remove(id);
                }
                else
                {
                    _disabledProbes.Add(id);
                }
            }
        }

        var notified = 0;
        if (matchedIds.Count > 0)
        {
            notified = await BroadcastSetProbesAsync(enable ? "enable" : "disable", matchedIds, ct).ConfigureAwait(false);
        }

        return new CollectorControlResponse
        {
            Ok = true,
            Message = $"{(enable ? "Enabled" : "Disabled")} {matchedIds.Count} probe(s) across {notified} connected process(es).",
            AffectedProbeIds = matchedIds,
            NotifiedProcesses = notified,
            Status = BuildStatusSnapshot()
        };
    }

    private async Task<CollectorControlResponse> HandleProbesResetAsync(CancellationToken ct)
    {
        lock (_stateLock)
        {
            _disabledProbes.Clear();
        }

        var notified = await BroadcastSetProbesAsync("reset", [], ct).ConfigureAwait(false);
        return new CollectorControlResponse
        {
            Ok = true,
            Message = $"Reset probe overrides across {notified} connected process(es).",
            NotifiedProcesses = notified,
            Status = BuildStatusSnapshot()
        };
    }

    private async Task<int> BroadcastSetRecordingAsync(bool recording, string? sessionId, CancellationToken ct)
    {
        var active = _connections.Values.Where(c => c.IsConnected).ToList();
        var tasks = active.Select(c => SendSetRecordingAsync(c, recording, sessionId, ct));
        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        return results.Count(r => r);
    }

    private async Task<int> BroadcastSetProbesAsync(string action, List<string> probeIds, CancellationToken ct)
    {
        var active = _connections.Values.Where(c => c.IsConnected).ToList();
        var tasks = active.Select(c => SendSetProbesAsync(c, action, probeIds, ct));
        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        return results.Count(r => r);
    }

    private async Task BroadcastFlushStatsAsync(CancellationToken ct)
    {
        var active = _connections.Values.Where(c => c.IsConnected).ToList();
        var tasks = active.Select(c => SendFlushStatsAsync(c, ct));
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private Task<bool> SendSetRecordingAsync(RuntimeConnection conn, bool recording, string? sessionId, CancellationToken ct)
    {
        var reqId = NextRequestId();
        var json = JsonSerializer.Serialize(new
        {
            type = "set_recording",
            requestId = reqId,
            recording,
            sessionId
        }, ProbeJson.Compact);
        return conn.SendCommandAndWaitAckAsync(reqId, json, TimeSpan.FromMilliseconds(1500), ct);
    }

    private Task<bool> SendSetProbesAsync(RuntimeConnection conn, string action, List<string> probeIds, CancellationToken ct)
    {
        var reqId = NextRequestId();
        var json = JsonSerializer.Serialize(new
        {
            type = "set_probes",
            requestId = reqId,
            action,
            probeIds
        }, ProbeJson.Compact);
        return conn.SendCommandAndWaitAckAsync(reqId, json, TimeSpan.FromMilliseconds(1500), ct);
    }

    private Task<bool> SendFlushStatsAsync(RuntimeConnection conn, CancellationToken ct)
    {
        var reqId = NextRequestId();
        var json = JsonSerializer.Serialize(new
        {
            type = "flush_stats",
            requestId = reqId
        }, ProbeJson.Compact);
        return conn.SendCommandAndWaitAckAsync(reqId, json, TimeSpan.FromMilliseconds(1500), ct);
    }

    private string NextRequestId() => $"req-{Interlocked.Increment(ref _requestSequence)}";

    private void MergeManifest(ProbeManifest manifest)
    {
        lock (_stateLock)
        {
            foreach (var probe in manifest.Probes)
            {
                _knownProbes[probe.ProbeId] = probe;
            }

            if (_activeSession is not null && _activeSessionDir is not null)
            {
                PersistMergedManifestLocked();
            }
        }
    }

    private void PersistMergedManifestLocked()
    {
        if (_activeSession is null || _activeSessionDir is null)
        {
            return;
        }

        var manifestPath = Path.Combine(_activeSessionDir, "manifest.json");
        var manifest = File.Exists(manifestPath)
            ? JsonSerializer.Deserialize<ProbeManifest>(File.ReadAllText(manifestPath), ProbeJson.Pretty) ?? new ProbeManifest { Session = _activeSession.PlanSession }
            : new ProbeManifest { Session = _activeSession.PlanSession };

        var existingById = manifest.Probes.ToDictionary(p => p.ProbeId, StringComparer.Ordinal);
        foreach (var kv in _knownProbes)
        {
            existingById[kv.Key] = kv.Value;
        }

        manifest.Probes = existingById.Values.OrderBy(p => p.ProbeId, StringComparer.Ordinal).ToList();
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, ProbeJson.Pretty));
    }

    private static string? ResolveManifestPath(CollectorControlRequest req)
    {
        if (!string.IsNullOrWhiteSpace(req.ManifestPath) && File.Exists(req.ManifestPath))
        {
            return Path.GetFullPath(req.ManifestPath);
        }
        if (!string.IsNullOrWhiteSpace(req.WorkspacePath))
        {
            var candidate = Path.Combine(Path.GetFullPath(req.WorkspacePath), "probe-manifest.json");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }
        return null;
    }

    private StreamWriter GetOrCreateEventWriterLocked(int processId)
    {
        if (_processEventWriters.TryGetValue(processId, out var existing))
        {
            return existing;
        }

        var path = Path.Combine(_activeSessionDir!, $"events-{processId}.jsonl");
        var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, 16384);
        var writer = new StreamWriter(fs, new UTF8Encoding(false), 16384);
        _processEventWriters[processId] = writer;
        return writer;
    }

    private void FlushAllWritersLocked()
    {
        foreach (var w in _processEventWriters.Values)
        {
            try { w.Flush(); } catch { }
        }
    }

    private void CloseAllWriters()
    {
        lock (_stateLock)
        {
            CloseAllWritersLocked();
        }
    }

    private void CloseAllWritersLocked()
    {
        foreach (var w in _processEventWriters.Values)
        {
            try
            {
                w.Flush();
                w.Dispose();
            }
            catch { }
        }
        _processEventWriters.Clear();
    }

    private CollectorControlResponse BuildStatusResponse()
    {
        var status = BuildStatusSnapshot();
        var sessionText = string.IsNullOrWhiteSpace(status.ActiveSessionId) ? "none" : status.ActiveSessionId;
        var workspaceText = string.IsNullOrWhiteSpace(status.WorkspacePath) ? "none" : status.WorkspacePath;
        return new CollectorControlResponse
        {
            Ok = true,
            Message =
                $"Collector [{status.State}] PID={status.CollectorPid}: pipe='{status.PipePrefix}' (control='{status.ControlPipe}', runtime='{status.RuntimePipe}'), " +
                $"session='{sessionText}', workspace='{workspaceText}', processes={status.ConnectedProcessCount}, events={status.TotalEventsReceived}, " +
                $"markers={status.MarkerCount}, probes={status.ManifestProbeCount} (disabled={status.DisabledProbeCount}).",
            Status = status
        };
    }

    private CollectorStatus BuildStatusSnapshot()
    {
        var processes = BuildProcessList();
        lock (_stateLock)
        {
            var workspacePath = string.IsNullOrWhiteSpace(_activeSession?.WorkspacePath)
                ? null
                : _activeSession.WorkspacePath;
            return new CollectorStatus
            {
                PipePrefix = _pipePrefix,
                ControlPipe = _controlPipeName,
                RuntimePipe = _runtimePipeName,
                CollectorPid = Environment.ProcessId,
                State = _state,
                ActiveSessionId = _activeSession?.SessionId,
                SessionDirectory = _activeSessionDir,
                WorkspacePath = workspacePath,
                ConnectedProcessCount = processes.Count(p => p.IsConnected),
                TotalEventsReceived = _totalEventsReceived,
                MarkerCount = _markerSequence,
                ManifestProbeCount = _knownProbes.Count,
                DisabledProbeCount = _disabledProbes.Count,
                StartedUtc = _startedUtc,
                Processes = processes
            };
        }
    }

    private List<ConnectedProcessInfo> BuildProcessList() =>
        _connections.Values
            .Select(c => c.ToInfo())
            .OrderByDescending(p => p.IsConnected)
            .ThenBy(p => p.ProcessId)
            .ToList();

    private static bool MatchesProbeFilter(ProbeMetadata p, CollectorControlRequest req)
    {
        if (!string.IsNullOrWhiteSpace(req.ProbeId) &&
            !GlobMatcher.IsMatch(p.ProbeId, req.ProbeId))
        {
            return false;
        }
        if (!string.IsNullOrWhiteSpace(req.ProjectPattern) &&
            !GlobMatcher.IsMatch(p.Project, req.ProjectPattern))
        {
            return false;
        }
        if (!string.IsNullOrWhiteSpace(req.NamespacePattern) &&
            !GlobMatcher.IsMatch(p.Namespace, req.NamespacePattern))
        {
            return false;
        }
        if (!string.IsNullOrWhiteSpace(req.TypePattern) &&
            !GlobMatcher.IsMatch(p.Type, req.TypePattern) &&
            !p.Type.Contains(req.TypePattern, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (!string.IsNullOrWhiteSpace(req.MethodPattern) &&
            !GlobMatcher.IsMatch(p.Method, req.MethodPattern) &&
            !GlobMatcher.IsMatch(p.SymbolDisplay, req.MethodPattern) &&
            !p.SymbolDisplay.Contains(req.MethodPattern, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return true;
    }

    private sealed class RuntimeConnection : IDisposable
    {
        private readonly NamedPipeServerStream _pipe;
        private readonly StreamWriter _writer;
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _pendingAcks = new(StringComparer.Ordinal);

        private volatile bool _isConnected = true;
        private long _eventsReceived;
        private long _droppedEvents;

        public RuntimeConnection(string connectionId, NamedPipeServerStream pipe)
        {
            ConnectionId = connectionId;
            _pipe = pipe;
            _writer = new StreamWriter(pipe, new UTF8Encoding(false), 8192, leaveOpen: true) { AutoFlush = true };
            ConnectedUtc = DateTime.UtcNow;
            LastSeenUtc = ConnectedUtc;
        }

        public string ConnectionId { get; }
        public int ProcessId { get; private set; }
        public string ProcessName { get; private set; } = "connecting";
        public string MachineName { get; private set; } = Environment.MachineName;
        public string? ManifestPath { get; private set; }
        public DateTime ConnectedUtc { get; }
        public DateTime LastSeenUtc { get; private set; }
        public bool IsConnected => _isConnected && _pipe.IsConnected;
        public bool IsRecording { get; private set; }

        public void UpdateHello(int pid, string processName, string machineName, string? manifestPath, bool isRecording)
        {
            ProcessId = pid;
            ProcessName = processName;
            MachineName = machineName;
            ManifestPath = manifestPath;
            IsRecording = isRecording;
            LastSeenUtc = DateTime.UtcNow;
        }

        public void IncrementEventCount()
        {
            Interlocked.Increment(ref _eventsReceived);
            LastSeenUtc = DateTime.UtcNow;
        }

        public void UpdateStats(long dropped, bool isRecording)
        {
            Interlocked.Exchange(ref _droppedEvents, dropped);
            IsRecording = isRecording;
            LastSeenUtc = DateTime.UtcNow;
        }

        public void MarkDisconnected()
        {
            _isConnected = false;
            foreach (var kv in _pendingAcks)
            {
                kv.Value.TrySetResult(false);
            }
            _pendingAcks.Clear();
        }

        public void CompleteAck(string requestId)
        {
            if (_pendingAcks.TryRemove(requestId, out var tcs))
            {
                tcs.TrySetResult(true);
            }
        }

        public async Task SendRawLineAsync(string jsonLine, CancellationToken ct)
        {
            if (!IsConnected)
            {
                return;
            }

            try
            {
                await _writeLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await _writer.WriteLineAsync(jsonLine.AsMemory(), ct).ConfigureAwait(false);
                    await _writer.FlushAsync(ct).ConfigureAwait(false);
                }
                finally
                {
                    _writeLock.Release();
                }
            }
            catch
            {
                // Ignore transient disconnect.
            }
        }

        public async Task<bool> SendCommandAndWaitAckAsync(string requestId, string jsonLine, TimeSpan timeout, CancellationToken ct)
        {
            if (!IsConnected)
            {
                return false;
            }

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingAcks[requestId] = tcs;

            try
            {
                await _writeLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await _writer.WriteLineAsync(jsonLine.AsMemory(), ct).ConfigureAwait(false);
                    await _writer.FlushAsync(ct).ConfigureAwait(false);
                }
                finally
                {
                    _writeLock.Release();
                }

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(timeout);
                try
                {
                    return await tcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return false;
                }
            }
            catch
            {
                return false;
            }
            finally
            {
                _pendingAcks.TryRemove(requestId, out _);
            }
        }

        public ConnectedProcessInfo ToInfo() => new()
        {
            ProcessId = ProcessId,
            ProcessName = ProcessName,
            MachineName = MachineName,
            ConnectedUtc = ConnectedUtc,
            LastSeenUtc = LastSeenUtc,
            IsConnected = IsConnected,
            ManifestPath = ManifestPath,
            EventsReceived = Interlocked.Read(ref _eventsReceived),
            DroppedEvents = Interlocked.Read(ref _droppedEvents),
            IsRecording = IsRecording
        };

        public void Dispose()
        {
            _isConnected = false;
            try { _writer.Dispose(); } catch { }
            try { _pipe.Dispose(); } catch { }
            _writeLock.Dispose();
        }
    }
}
