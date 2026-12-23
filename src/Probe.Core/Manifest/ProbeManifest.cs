using System.Security.Cryptography;
using System.Text;

namespace Probe.Core.Manifest;

public sealed class ProbeManifest
{
    public int Version { get; set; } = 1;
    public string Session { get; set; } = string.Empty;
    public string OriginalSolutionPath { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public string PlanSha256 { get; set; } = string.Empty;
    public List<ProbeMetadata> Probes { get; set; } = [];
    public List<SkippedTarget> Skipped { get; set; } = [];
    public List<SourceFileChecksum> SourceChecksums { get; set; } = [];
}

public sealed class ProbeMetadata
{
    public string ProbeId { get; set; } = string.Empty;
    public string ProbeKind { get; set; } = "method";
    public string Project { get; set; } = string.Empty;
    public string Assembly { get; set; } = string.Empty;
    public string Namespace { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    public string Method { get; set; } = string.Empty;
    public string SymbolDisplay { get; set; } = string.Empty;
    public string Signature { get; set; } = string.Empty;
    public string FilePath { get; set; } = string.Empty;
    public string RelativeFilePath { get; set; } = string.Empty;
    public int StartLine { get; set; }
    public int EndLine { get; set; }
    public bool IsAsync { get; set; }
    public string ReturnType { get; set; } = string.Empty;
    public string? Detail { get; set; }
    public string SourceSha256 { get; set; } = string.Empty;
    public List<string> AvailableProbeTypes { get; set; } = [];
}

public sealed class SkippedTarget
{
    public string Project { get; set; } = string.Empty;
    public string SymbolDisplay { get; set; } = string.Empty;
    public string FilePath { get; set; } = string.Empty;
    public int Line { get; set; }
    public string ReasonCode { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
}

public sealed class SourceFileChecksum
{
    public string RelativePath { get; set; } = string.Empty;
    public string OriginalPath { get; set; } = string.Empty;
    public string Sha256 { get; set; } = string.Empty;
}

public sealed class WorkspaceState
{
    public string Session { get; set; } = string.Empty;
    public string WorkspacePath { get; set; } = string.Empty;
    public string OriginalSolutionPath { get; set; } = string.Empty;
    public string IsolatedSolutionPath { get; set; } = string.Empty;
    public string ManifestPath { get; set; } = string.Empty;
    public string PlanPath { get; set; } = string.Empty;
    public string PlanSha256 { get; set; } = string.Empty;
    public DateTime InstrumentedUtc { get; set; }
    public DateTime? LastBuiltUtc { get; set; }
    public bool BuildSucceeded { get; set; }
    public string? CollectorPipePrefix { get; set; }
    public string? CollectorRuntimePipe { get; set; }
    public Dictionary<string, string> BuiltProjectOutputs { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> InstrumentedProjects { get; set; } = [];
}

public static class ChecksumUtility
{
    public static string ComputeSha256(string content)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    public static string ComputeFileSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}

public sealed record StaleFileEntry(string RelativePath, string OriginalPath, string ExpectedSha256, string? CurrentSha256, bool Missing);

public static class StalenessChecker
{
    public static List<StaleFileEntry> Check(ProbeManifest manifest)
    {
        var stale = new List<StaleFileEntry>();
        foreach (var entry in manifest.SourceChecksums)
        {
            if (!File.Exists(entry.OriginalPath))
            {
                stale.Add(new StaleFileEntry(entry.RelativePath, entry.OriginalPath, entry.Sha256, null, Missing: true));
                continue;
            }

            var current = ChecksumUtility.ComputeFileSha256(entry.OriginalPath);
            if (!string.Equals(current, entry.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                stale.Add(new StaleFileEntry(entry.RelativePath, entry.OriginalPath, entry.Sha256, current, Missing: false));
            }
        }

        return stale;
    }
}
