using System.Security.Cryptography;
using System.Text;

namespace Probe.Core.Collector;

public static class ProbePipeNaming
{
    public static string GetDefaultPipePrefix()
    {
        var envOverride = Environment.GetEnvironmentVariable("PROBE_PIPE_NAME");
        if (!string.IsNullOrWhiteSpace(envOverride))
        {
            return envOverride.Trim();
        }

        var identity = $"{Environment.UserDomainName}\\{Environment.UserName}".ToLowerInvariant();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..12].ToLowerInvariant();
        return $"probe-net-{hash}";
    }

    public const string ControlPipeSuffix = "-control";
    public const string RuntimePipeSuffix = "-runtime";

    public static string GetControlPipeName(string? prefix = null) =>
        $"{(string.IsNullOrWhiteSpace(prefix) ? GetDefaultPipePrefix() : prefix.Trim())}{ControlPipeSuffix}";

    public static string GetRuntimePipeName(string? prefix = null) =>
        $"{(string.IsNullOrWhiteSpace(prefix) ? GetDefaultPipePrefix() : prefix.Trim())}{RuntimePipeSuffix}";

    public static bool TryExtractPrefixFromRuntimePipe(string? runtimePipeName, out string prefix)
    {
        prefix = string.Empty;
        if (string.IsNullOrWhiteSpace(runtimePipeName))
        {
            return false;
        }

        var trimmed = runtimePipeName.Trim();
        if (trimmed.Length > RuntimePipeSuffix.Length &&
            trimmed.EndsWith(RuntimePipeSuffix, StringComparison.OrdinalIgnoreCase))
        {
            var candidate = trimmed[..^RuntimePipeSuffix.Length].Trim();
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                prefix = candidate;
                return true;
            }
        }

        return false;
    }
}

public sealed class ScenarioMarker
{
    public string MarkerId { get; set; } = string.Empty;
    public string SessionId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Phase { get; set; } = "point";
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
    public long TimestampUtcTicks { get; set; } = DateTime.UtcNow.Ticks;
    public string? Details { get; set; }
}

public sealed class ConnectedProcessInfo
{
    public int ProcessId { get; set; }
    public string ProcessName { get; set; } = string.Empty;
    public string MachineName { get; set; } = string.Empty;
    public DateTime ConnectedUtc { get; set; }
    public DateTime LastSeenUtc { get; set; }
    public bool IsConnected { get; set; }
    public string? ManifestPath { get; set; }
    public long EventsReceived { get; set; }
    public long DroppedEvents { get; set; }
    public bool IsRecording { get; set; }
}

public sealed class RuntimeProbeState
{
    public string ProbeId { get; set; } = string.Empty;
    public string ProbeKind { get; set; } = "method";
    public string Project { get; set; } = string.Empty;
    public string Namespace { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    public string Method { get; set; } = string.Empty;
    public string Symbol { get; set; } = string.Empty;
    public string Signature { get; set; } = string.Empty;
    public string File { get; set; } = string.Empty;
    public int Line { get; set; }
    public bool Enabled { get; set; } = true;
}

public sealed class CollectorStatus
{
    public string PipePrefix { get; set; } = string.Empty;
    public string ControlPipe { get; set; } = string.Empty;
    public string RuntimePipe { get; set; } = string.Empty;
    public string? PipeSource { get; set; }
    public int CollectorPid { get; set; }
    public string State { get; set; } = "idle";
    public string? ActiveSessionId { get; set; }
    public string? SessionDirectory { get; set; }
    public string? WorkspacePath { get; set; }
    public string? WorkspaceConfiguredPipePrefix { get; set; }
    public string? WorkspaceConfiguredRuntimePipe { get; set; }
    public bool PipeMismatch { get; set; }
    public int ConnectedProcessCount { get; set; }
    public long TotalEventsReceived { get; set; }
    public int MarkerCount { get; set; }
    public int ManifestProbeCount { get; set; }
    public int DisabledProbeCount { get; set; }
    public DateTime StartedUtc { get; set; }
    public List<ConnectedProcessInfo> Processes { get; set; } = [];
}

public sealed class CollectorControlRequest
{
    public string Command { get; set; } = string.Empty;
    public string? SessionName { get; set; }
    public string? Scenario { get; set; }
    public string? WorkspacePath { get; set; }
    public string? ManifestPath { get; set; }
    public string? MarkerName { get; set; }
    public string? MarkerPhase { get; set; }
    public string? MarkerDetails { get; set; }
    public string? ProbeId { get; set; }
    public string? MethodPattern { get; set; }
    public string? TypePattern { get; set; }
    public string? NamespacePattern { get; set; }
    public string? ProjectPattern { get; set; }
    public bool ShutdownServer { get; set; }
}

public sealed class CollectorControlResponse
{
    public bool Ok { get; set; }
    public string? Message { get; set; }
    public CollectorStatus? Status { get; set; }
    public ScenarioMarker? Marker { get; set; }
    public List<ConnectedProcessInfo>? Processes { get; set; }
    public List<RuntimeProbeState>? Probes { get; set; }
    public List<string>? AffectedProbeIds { get; set; }
    public int NotifiedProcesses { get; set; }
    public List<string> Warnings { get; set; } = [];
}
