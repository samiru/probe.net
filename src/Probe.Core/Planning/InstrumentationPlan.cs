namespace Probe.Core.Planning;

public static class ProbeKindNames
{
    public const string Method = "method";
    public const string Await = "await";
    public const string Invocation = "invocation";
    public const string Block = "block";
    public const string Statement = "statement";
    public const string Loop = "loop";
    public const string Branch = "branch";
    public const string Counter = "counter";
    public const string Value = "value";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        Method, Await, Invocation, Block, Statement, Loop, Branch, Counter, Value
    };

    public static readonly IReadOnlySet<string> ImplementedInCurrentPhase = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        Method, Await, Invocation, Block, Statement, Loop, Branch, Counter, Value
    };
}

public sealed class InstrumentationPlan
{
    public int Version { get; set; } = 1;
    public string Session { get; set; } = string.Empty;
    public string Solution { get; set; } = string.Empty;
    public List<TargetSelector> Targets { get; set; } = [];
    public List<string> Exclude { get; set; } = [];
    public PlanOptions Options { get; set; } = new();
}

public sealed class TargetSelector
{
    public string? Project { get; set; }
    public string? Assembly { get; set; }
    public string? Namespace { get; set; }
    public string? Type { get; set; }
    public string? Method { get; set; }
    public string? Signature { get; set; }
    public string? File { get; set; }
    public LineRange? Lines { get; set; }
    public string? NodeKind { get; set; }
    public string? ProbeId { get; set; }
    public List<string> Probes { get; set; } = [ProbeKindNames.Method];

    public bool HasAnyFilter() =>
        !string.IsNullOrWhiteSpace(Project) ||
        !string.IsNullOrWhiteSpace(Assembly) ||
        !string.IsNullOrWhiteSpace(Namespace) ||
        !string.IsNullOrWhiteSpace(Type) ||
        !string.IsNullOrWhiteSpace(Method) ||
        !string.IsNullOrWhiteSpace(Signature) ||
        !string.IsNullOrWhiteSpace(File) ||
        Lines is not null ||
        !string.IsNullOrWhiteSpace(NodeKind) ||
        !string.IsNullOrWhiteSpace(ProbeId);
}

public sealed class LineRange
{
    public int Start { get; set; }
    public int End { get; set; }
}

public sealed class PlanOptions
{
    public bool CaptureArguments { get; set; } = false;
    public bool CaptureReturnValues { get; set; } = false;
    public bool CaptureExceptions { get; set; } = true;
    public bool CaptureExceptionMessages { get; set; } = false;
    public bool CaptureAllocations { get; set; } = false;
    public bool CaptureThreadId { get; set; } = true;
    public bool CaptureTimestamp { get; set; } = true;
    public int BufferCapacity { get; set; } = 65536;
    public double SampleRate { get; set; } = 1.0;
}
