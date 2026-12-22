using System.Text.RegularExpressions;

namespace Probe.Core.Planning;

public sealed class PlanValidationResult
{
    public bool IsValid => Errors.Count == 0;
    public List<string> Errors { get; } = [];
    public List<string> Warnings { get; } = [];
}

public static partial class PlanValidator
{
    [GeneratedRegex("^[A-Za-z0-9._-]+$")]
    private static partial Regex SessionNameRegex();

    public static PlanValidationResult Validate(InstrumentationPlan? plan, string? baseDirectory = null)
    {
        var result = new PlanValidationResult();
        if (plan is null)
        {
            result.Errors.Add("Instrumentation plan is null.");
            return result;
        }

        if (plan.Version != 1)
        {
            result.Errors.Add($"Unsupported plan version '{plan.Version}'. Expected version 1.");
        }

        if (string.IsNullOrWhiteSpace(plan.Session))
        {
            result.Errors.Add("Plan 'session' is required.");
        }
        else if (!SessionNameRegex().IsMatch(plan.Session))
        {
            result.Errors.Add($"Plan 'session' ('{plan.Session}') must match ^[A-Za-z0-9._-]+$.");
        }

        if (string.IsNullOrWhiteSpace(plan.Solution))
        {
            result.Errors.Add("Plan 'solution' path is required.");
        }
        else if (!string.IsNullOrWhiteSpace(baseDirectory))
        {
            var resolved = Path.IsPathRooted(plan.Solution)
                ? plan.Solution
                : Path.GetFullPath(Path.Combine(baseDirectory, plan.Solution));
            if (!File.Exists(resolved))
            {
                result.Errors.Add($"Target solution/project not found at '{resolved}'.");
            }
        }

        if (plan.Targets is null || plan.Targets.Count == 0)
        {
            result.Errors.Add("Plan must define at least one target selector.");
        }
        else
        {
            for (var i = 0; i < plan.Targets.Count; i++)
            {
                var target = plan.Targets[i];
                if (!target.HasAnyFilter())
                {
                    result.Errors.Add($"Target[{i}] must specify at least one selector filter (project, assembly, namespace, type, method, signature, file, lines, nodeKind, or probeId).");
                }

                if (target.Lines is not null)
                {
                    if (target.Lines.Start < 1)
                    {
                        result.Errors.Add($"Target[{i}].lines.start must be >= 1.");
                    }
                    if (target.Lines.End < target.Lines.Start)
                    {
                        result.Errors.Add($"Target[{i}].lines.end ({target.Lines.End}) must be >= start ({target.Lines.Start}).");
                    }
                }

                if (target.Probes is null || target.Probes.Count == 0)
                {
                    result.Errors.Add($"Target[{i}] must specify at least one probe type.");
                }
                else
                {
                    foreach (var probe in target.Probes)
                    {
                        if (!ProbeKindNames.All.Contains(probe))
                        {
                            result.Errors.Add($"Target[{i}] specifies unknown probe type '{probe}'.");
                        }
                        else if (!ProbeKindNames.ImplementedInCurrentPhase.Contains(probe))
                        {
                            result.Warnings.Add($"Target[{i}] requests probe type '{probe}', which is scheduled for a later phase and will be skipped in Phase 1.");
                        }
                    }
                }
            }
        }

        if (plan.Options is not null)
        {
            if (plan.Options.BufferCapacity < 64)
            {
                result.Errors.Add("options.bufferCapacity must be >= 64.");
            }
            if (plan.Options.SampleRate is < 0.0 or > 1.0)
            {
                result.Errors.Add("options.sampleRate must be between 0.0 and 1.0.");
            }
            if (plan.Options.CaptureArguments || plan.Options.CaptureReturnValues || plan.Options.CaptureExceptionMessages)
            {
                result.Warnings.Add("Sensitive data capture options are enabled; Phase 1 privacy safeguards keep argument/return/exception-message capture disabled.");
            }
        }

        return result;
    }
}
