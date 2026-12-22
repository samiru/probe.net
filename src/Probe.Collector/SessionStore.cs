using System.Diagnostics;
using System.Text.Json;
using Probe.Core.Collector;
using Probe.Core.Diagnostics;
using Probe.Core.Json;
using Probe.Core.Manifest;
using Probe.Core.Safety;
using Probe.Core.Telemetry;

namespace Probe.Collector;

public sealed record LoadedSessionData(
    SessionMetadata Metadata,
    ProbeManifest Manifest,
    List<ProbeEvent> Events,
    List<RuntimeProcessStats> ProcessStats,
    List<ScenarioMarker> Markers,
    List<RuntimeDiagnosticsSample> DiagnosticsSamples,
    List<BrowserPaintMeasurement> BrowserMeasurements);

public sealed record ProcessRunResult(
    SessionMetadata Metadata,
    int ExitCode,
    string StandardOutput,
    string StandardError,
    string EventsFilePath,
    string StatsFilePath);

public sealed class SessionStore
{
    private readonly string _sessionsRoot;

    public SessionStore(string sessionsRoot)
    {
        _sessionsRoot = Path.GetFullPath(sessionsRoot);
        Directory.CreateDirectory(_sessionsRoot);
    }

    public string SessionsRoot => _sessionsRoot;

    public string GetSessionDirectory(string sessionId) => Path.Combine(_sessionsRoot, sessionId);

    public SessionMetadata CreateSession(
        string planSession,
        string workspacePath,
        string? manifestPath,
        string? targetProject,
        string? targetAssemblyPath,
        string? scenario = null)
    {
        var timestamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff");
        var safeName = string.IsNullOrWhiteSpace(planSession) ? "session" : planSession.Trim();
        var idCheck = WorkspacePathPolicy.Default.ValidateSessionIdentifier(safeName);
        if (!idCheck.IsAllowed)
        {
            throw new WorkspaceSafetyException(idCheck.ReasonCode!, idCheck.Reason!);
        }

        var sessionId = $"{safeName}-{timestamp}";
        var dir = WorkspacePathPolicy.Default.NormalizePath(GetSessionDirectory(sessionId));
        Directory.CreateDirectory(dir);

        var marker = new WorkspaceOwnershipMarker
        {
            Kind = WorkspaceOwnershipMarker.SessionKind,
            SchemaVersion = 1,
            Id = Guid.NewGuid().ToString("N"),
            Session = sessionId,
            CanonicalPath = dir,
            CreatedUtc = DateTime.UtcNow
        };
        File.WriteAllText(
            Path.Combine(dir, WorkspaceOwnershipMarker.SessionFileName),
            JsonSerializer.Serialize(marker, ProbeJson.Pretty));

        var destManifestPath = Path.Combine(dir, "manifest.json");
        if (!string.IsNullOrWhiteSpace(manifestPath) && File.Exists(manifestPath))
        {
            File.Copy(manifestPath, destManifestPath, overwrite: true);
        }
        else
        {
            var emptyManifest = new ProbeManifest { Session = safeName };
            File.WriteAllText(destManifestPath, JsonSerializer.Serialize(emptyManifest, ProbeJson.Pretty));
        }

        var metadata = new SessionMetadata
        {
            SessionId = sessionId,
            PlanSession = safeName,
            Scenario = scenario,
            CreatedUtc = DateTime.UtcNow,
            WorkspacePath = workspacePath,
            ManifestPath = destManifestPath,
            TargetProject = targetProject,
            TargetAssemblyPath = targetAssemblyPath,
            Status = "running"
        };

        SaveMetadata(metadata);
        return metadata;
    }

    public void SaveMetadata(SessionMetadata metadata)
    {
        var dir = GetSessionDirectory(metadata.SessionId);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "session.json");
        File.WriteAllText(path, JsonSerializer.Serialize(metadata, ProbeJson.Pretty));
    }

    public List<SessionMetadata> ListSessions()
    {
        if (!Directory.Exists(_sessionsRoot))
        {
            return [];
        }

        var list = new List<SessionMetadata>();
        foreach (var dir in Directory.EnumerateDirectories(_sessionsRoot))
        {
            var metaPath = Path.Combine(dir, "session.json");
            if (!File.Exists(metaPath))
            {
                continue;
            }

            try
            {
                var meta = JsonSerializer.Deserialize<SessionMetadata>(File.ReadAllText(metaPath), ProbeJson.Pretty);
                if (meta is not null)
                {
                    list.Add(meta);
                }
            }
            catch
            {
                // Ignore corrupted session entries during listing.
            }
        }

        return list.OrderByDescending(s => s.CreatedUtc).ToList();
    }

    public string ResolveSessionId(string? sessionIdOrLatest)
    {
        if (string.IsNullOrWhiteSpace(sessionIdOrLatest) ||
            sessionIdOrLatest.Equals("latest", StringComparison.OrdinalIgnoreCase) ||
            sessionIdOrLatest.Equals("current", StringComparison.OrdinalIgnoreCase))
        {
            var latest = ListSessions().FirstOrDefault()
                ?? throw new InvalidOperationException("No recorded probe sessions found.");
            return latest.SessionId;
        }

        var exactDir = GetSessionDirectory(sessionIdOrLatest);
        if (Directory.Exists(exactDir))
        {
            return sessionIdOrLatest;
        }

        var byPlan = ListSessions()
            .FirstOrDefault(s => string.Equals(s.PlanSession, sessionIdOrLatest, StringComparison.OrdinalIgnoreCase));
        if (byPlan is not null)
        {
            return byPlan.SessionId;
        }

        throw new FileNotFoundException($"Session '{sessionIdOrLatest}' not found under '{_sessionsRoot}'.");
    }

    public LoadedSessionData LoadSession(string? sessionIdOrLatest)
    {
        var sessionId = ResolveSessionId(sessionIdOrLatest);
        var dir = GetSessionDirectory(sessionId);

        var metaPath = Path.Combine(dir, "session.json");
        var metadata = File.Exists(metaPath)
            ? JsonSerializer.Deserialize<SessionMetadata>(ReadSharedText(metaPath), ProbeJson.Pretty) ?? new SessionMetadata { SessionId = sessionId }
            : new SessionMetadata { SessionId = sessionId };

        var manifestPath = Path.Combine(dir, "manifest.json");
        var manifest = File.Exists(manifestPath)
            ? JsonSerializer.Deserialize<ProbeManifest>(ReadSharedText(manifestPath), ProbeJson.Pretty) ?? new ProbeManifest { Session = sessionId }
            : new ProbeManifest { Session = sessionId };

        var events = new List<ProbeEvent>();
        foreach (var file in Directory.EnumerateFiles(dir, "events*.jsonl"))
        {
            foreach (var line in ReadSharedLines(file))
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                try
                {
                    var ev = JsonSerializer.Deserialize<ProbeEvent>(line, ProbeJson.Compact);
                    if (ev is not null)
                    {
                        events.Add(ev);
                    }
                }
                catch
                {
                    // Skip truncated final line if process terminated abruptly.
                }
            }
        }

        var stats = new List<RuntimeProcessStats>();
        foreach (var file in Directory.EnumerateFiles(dir, "stats*.json"))
        {
            try
            {
                var st = JsonSerializer.Deserialize<RuntimeProcessStats>(ReadSharedText(file), ProbeJson.Pretty);
                if (st is not null)
                {
                    stats.Add(st);
                }
            }
            catch
            {
                // Ignore corrupted stats file.
            }
        }

        var markers = new List<ScenarioMarker>();
        var markersPath = Path.Combine(dir, "markers.jsonl");
        if (File.Exists(markersPath))
        {
            foreach (var line in ReadSharedLines(markersPath))
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                try
                {
                    var m = JsonSerializer.Deserialize<ScenarioMarker>(line, ProbeJson.Compact);
                    if (m is not null)
                    {
                        markers.Add(m);
                    }
                }
                catch
                {
                    // Ignore partial marker line.
                }
            }
        }

        var diagnostics = new List<RuntimeDiagnosticsSample>();
        foreach (var file in Directory.EnumerateFiles(dir, "diagnostics*.jsonl"))
        {
            foreach (var line in ReadSharedLines(file))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    var sample = JsonSerializer.Deserialize<RuntimeDiagnosticsSample>(line, ProbeJson.Compact);
                    if (sample is not null) diagnostics.Add(sample);
                }
                catch { }
            }
        }

        var browserMeasurements = new List<BrowserPaintMeasurement>();
        var pwPath = Path.Combine(dir, "playwright.json");
        if (File.Exists(pwPath))
        {
            try
            {
                var loaded = JsonSerializer.Deserialize<List<BrowserPaintMeasurement>>(ReadSharedText(pwPath), ProbeJson.Pretty);
                if (loaded is not null) browserMeasurements.AddRange(loaded);
            }
            catch { }
        }

        return new LoadedSessionData(metadata, manifest, events, stats, markers, diagnostics, browserMeasurements);
    }

    public int ImportPlaywrightMeasurements(string? sessionIdOrLatest, IReadOnlyList<BrowserPaintMeasurement> measurements)
    {
        var sessionId = ResolveSessionId(sessionIdOrLatest);
        var dir = GetSessionDirectory(sessionId);
        var pwPath = Path.Combine(dir, "playwright.json");

        var existing = new List<BrowserPaintMeasurement>();
        if (File.Exists(pwPath))
        {
            try
            {
                var prev = JsonSerializer.Deserialize<List<BrowserPaintMeasurement>>(ReadSharedText(pwPath), ProbeJson.Pretty);
                if (prev is not null) existing.AddRange(prev);
            }
            catch { }
        }

        existing.AddRange(measurements);
        File.WriteAllText(pwPath, JsonSerializer.Serialize(existing, ProbeJson.Pretty));

        // Also append scenario markers for timeline correlation
        var markersPath = Path.Combine(dir, "markers.jsonl");
        var idx = 0;
        foreach (var m in measurements)
        {
            idx++;
            var startMarker = new ScenarioMarker
            {
                MarkerId = $"pw-start-{idx:D4}",
                SessionId = sessionId,
                Name = $"Playwright:{m.Scenario}",
                Phase = "start",
                TimestampUtc = m.ActionStartUtc,
                TimestampUtcTicks = m.ActionStartUtc.Ticks,
                Details = m.Url
            };
            var paintMarker = new ScenarioMarker
            {
                MarkerId = $"pw-paint-{idx:D4}",
                SessionId = sessionId,
                Name = $"Playwright:{m.Scenario} (paint)",
                Phase = "end",
                TimestampUtc = m.PaintCompleteUtc,
                TimestampUtcTicks = m.PaintCompleteUtc.Ticks,
                Details = $"actionToPaintMs={m.ActionToPaintMs}"
            };
            File.AppendAllText(markersPath, JsonSerializer.Serialize(startMarker, ProbeJson.Compact) + Environment.NewLine);
            File.AppendAllText(markersPath, JsonSerializer.Serialize(paintMarker, ProbeJson.Compact) + Environment.NewLine);
        }

        return measurements.Count;
    }

    public (int RemovedCount, List<string> SkippedUnowned) CleanOwnedSessions(IEnumerable<string>? protectedRoots = null)
    {
        var skipped = new List<string>();
        if (!Directory.Exists(_sessionsRoot))
        {
            return (0, skipped);
        }

        var policy = WorkspacePathPolicy.Default;
        var roots = new List<string> { _sessionsRoot };
        if (protectedRoots is not null) roots.AddRange(protectedRoots);

        var count = 0;
        foreach (var dir in Directory.EnumerateDirectories(_sessionsRoot))
        {
            var check = policy.ValidateForSessionDeletion(dir, roots);
            if (!check.IsAllowed)
            {
                skipped.Add(dir);
                continue;
            }

            Directory.Delete(dir, recursive: true);
            count++;
        }

        return (count, skipped);
    }

    public int CleanAllSessions() => CleanOwnedSessions().RemovedCount;

    private static string ReadSharedText(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(fs);
        return reader.ReadToEnd();
    }

    private static IEnumerable<string> ReadSharedLines(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(fs);
        while (reader.ReadLine() is { } line)
        {
            yield return line;
        }
    }
}

public sealed class InstrumentedProcessRunner
{
    private readonly SessionStore _sessionStore;

    public InstrumentedProcessRunner(SessionStore sessionStore)
    {
        _sessionStore = sessionStore;
    }

    public async Task<ProcessRunResult> RunAsync(
        WorkspaceState workspaceState,
        string? projectName = null,
        IReadOnlyList<string>? appArgs = null,
        string? scenario = null,
        int bufferCapacity = 65536,
        string? collectorPipePrefix = null,
        bool captureDiagnostics = false,
        CancellationToken cancellationToken = default)
    {
        if (!workspaceState.BuildSucceeded || workspaceState.BuiltProjectOutputs.Count == 0)
        {
            throw new InvalidOperationException("Instrumented workspace has not been built yet. Run 'probe build' first.");
        }

        var (resolvedProject, targetDll) = ResolveTargetAssembly(workspaceState, projectName);
        var useCollector = !string.IsNullOrWhiteSpace(collectorPipePrefix);

        SessionMetadata metadata;
        string eventsPath = string.Empty;
        string statsPath = string.Empty;

        if (!useCollector)
        {
            metadata = _sessionStore.CreateSession(
                workspaceState.Session,
                workspaceState.WorkspacePath,
                workspaceState.ManifestPath,
                resolvedProject,
                targetDll,
                scenario);

            var sessionDir = _sessionStore.GetSessionDirectory(metadata.SessionId);
            eventsPath = Path.Combine(sessionDir, "events-main.jsonl");
            statsPath = Path.Combine(sessionDir, "stats-main.json");
        }
        else
        {
            metadata = new SessionMetadata
            {
                SessionId = "collector-managed",
                PlanSession = workspaceState.Session,
                Scenario = scenario,
                CreatedUtc = DateTime.UtcNow,
                WorkspacePath = workspaceState.WorkspacePath,
                ManifestPath = workspaceState.ManifestPath,
                TargetProject = resolvedProject,
                TargetAssemblyPath = targetDll,
                Status = "running"
            };
        }

        var argList = new List<string> { $"\"{targetDll}\"" };
        if (appArgs is not null)
        {
            foreach (var a in appArgs)
            {
                argList.Add(a.Contains(' ') ? $"\"{a}\"" : a);
            }
        }

        var psi = new ProcessStartInfo("dotnet", string.Join(' ', argList))
        {
            WorkingDirectory = Path.GetDirectoryName(targetDll) ?? workspaceState.WorkspacePath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        psi.Environment["PROBE_SESSION_ID"] = metadata.SessionId;
        psi.Environment["PROBE_MANIFEST_PATH"] = workspaceState.ManifestPath;
        psi.Environment["PROBE_ENABLED"] = "1";
        psi.Environment["PROBE_BUFFER_CAPACITY"] = bufferCapacity.ToString();
        if (captureDiagnostics)
        {
            psi.Environment["PROBE_CAPTURE_DIAGNOSTICS"] = "1";
        }

        if (useCollector)
        {
            psi.Environment["PROBE_COLLECTOR_PIPE"] = ProbePipeNaming.GetRuntimePipeName(collectorPipePrefix);
        }
        else
        {
            psi.Environment["PROBE_OUTPUT_PATH"] = eventsPath;
            psi.Environment["PROBE_STATS_PATH"] = statsPath;
        }

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to launch instrumented assembly '{targetDll}'.");

        metadata.ProcessIds.Add(process.Id);
        if (!useCollector)
        {
            _sessionStore.SaveMetadata(metadata);
        }

        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);

        metadata.CompletedUtc = DateTime.UtcNow;
        metadata.ExitCode = process.ExitCode;
        metadata.Status = process.ExitCode == 0 ? "completed" : "failed";
        if (!useCollector)
        {
            _sessionStore.SaveMetadata(metadata);
        }

        return new ProcessRunResult(metadata, process.ExitCode, stdout, stderr, eventsPath, statsPath);
    }

    private static (string ProjectName, string DllPath) ResolveTargetAssembly(WorkspaceState state, string? requestedProject)
    {
        if (!string.IsNullOrWhiteSpace(requestedProject))
        {
            if (state.BuiltProjectOutputs.TryGetValue(requestedProject, out var dll))
            {
                return (requestedProject, dll);
            }
            throw new InvalidOperationException(
                $"Built output for project '{requestedProject}' not found. Available: {string.Join(", ", state.BuiltProjectOutputs.Keys)}");
        }

        var executables = state.BuiltProjectOutputs
            .Where(kv => File.Exists(Path.ChangeExtension(kv.Value, ".runtimeconfig.json")))
            .ToList();

        if (executables.Count == 1)
        {
            return (executables[0].Key, executables[0].Value);
        }

        if (executables.Count > 1)
        {
            var instrumentedExec = executables.FirstOrDefault(kv =>
                state.InstrumentedProjects.Contains(kv.Key, StringComparer.OrdinalIgnoreCase));
            if (instrumentedExec.Key is not null)
            {
                return (instrumentedExec.Key, instrumentedExec.Value);
            }
            throw new InvalidOperationException(
                $"Multiple executable projects found ({string.Join(", ", executables.Select(e => e.Key))}). Specify one with --project.");
        }

        var first = state.BuiltProjectOutputs.First();
        return (first.Key, first.Value);
    }
}
