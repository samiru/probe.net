using Probe.Core.Manifest;

namespace Probe.Core.Inspection;

public sealed class SolutionInspectionResult
{
    public string SolutionPath { get; set; } = string.Empty;
    public List<ProjectInspection> Projects { get; set; } = [];
    public List<string> Diagnostics { get; set; } = [];
}

public sealed class ProjectInspection
{
    public string Name { get; set; } = string.Empty;
    public string AssemblyName { get; set; } = string.Empty;
    public string FilePath { get; set; } = string.Empty;
    public int DocumentCount { get; set; }
    public List<TypeInspection> Types { get; set; } = [];
}

public sealed class TypeInspection
{
    public string Namespace { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string FullName { get; set; } = string.Empty;
    public List<MethodInspection> Methods { get; set; } = [];
}

public sealed class MethodInspection
{
    public string Name { get; set; } = string.Empty;
    public string SymbolDisplay { get; set; } = string.Empty;
    public string Signature { get; set; } = string.Empty;
    public string ReturnType { get; set; } = string.Empty;
    public bool IsAsync { get; set; }
    public string FilePath { get; set; } = string.Empty;
    public string RelativeFilePath { get; set; } = string.Empty;
    public int StartLine { get; set; }
    public int EndLine { get; set; }
    public bool Instrumentable { get; set; }
    public string? SkipReasonCode { get; set; }
    public string? SkipReason { get; set; }
    public List<string> AvailableProbeTypes { get; set; } = [];
}

public sealed class PlanPreviewResult
{
    public string Session { get; set; } = string.Empty;
    public string SolutionPath { get; set; } = string.Empty;
    public int MatchedProbeCount { get; set; }
    public int SkippedTargetCount { get; set; }
    public List<ProbeMetadata> MatchedProbes { get; set; } = [];
    public List<SkippedTarget> SkippedTargets { get; set; } = [];
    public List<string> Warnings { get; set; } = [];
}
