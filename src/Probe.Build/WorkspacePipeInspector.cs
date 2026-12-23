using System.Text.Json;
using Probe.Core.Collector;
using Probe.Core.Json;
using Probe.Core.Manifest;

namespace Probe.Build;

public sealed record LaunchProfilePipeEntry(
    string LaunchSettingsPath,
    string RelativePath,
    string ProfileName,
    string RuntimePipeName,
    bool IsProbeProfile);

public sealed record WorkspacePipeInspection(
    string WorkspacePath,
    string? StatePipePrefix,
    string? StateRuntimePipe,
    List<LaunchProfilePipeEntry> LaunchProfilePipes,
    string? ResolvedPipePrefix,
    string? ResolvedRuntimePipe,
    bool HasConflictingProfiles,
    List<string> Warnings);

public sealed record CollectorPipeResolution(
    string PipePrefix,
    string ControlPipe,
    string RuntimePipe,
    string PipeSource,
    string? WorkspacePath,
    string? WorkspaceConfiguredPipePrefix,
    string? WorkspaceConfiguredRuntimePipe,
    bool PipeMismatch,
    List<string> Warnings);

/// <summary>
/// Inspects an isolated instrumented workspace's launchSettings.json profiles and
/// workspace-state.json to resolve and validate PROBE_COLLECTOR_PIPE settings.
/// </summary>
public static class WorkspacePipeInspector
{
    private static readonly HashSet<string> SkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", ".git", ".vs", "_probe_runtime", "node_modules"
    };

    private static readonly JsonDocumentOptions LenientJsonOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public static WorkspacePipeInspection Inspect(string workspacePath)
    {
        var fullWorkspace = Path.GetFullPath(workspacePath);
        var entries = new List<LaunchProfilePipeEntry>();
        var warnings = new List<string>();
        string? statePipePrefix = null;
        string? stateRuntimePipe = null;

        if (!Directory.Exists(fullWorkspace))
        {
            return new WorkspacePipeInspection(
                fullWorkspace, null, null, entries, null, null, HasConflictingProfiles: false, warnings);
        }

        // 1. Read workspace-state.json if available
        var statePath = Path.Combine(fullWorkspace, "workspace-state.json");
        if (File.Exists(statePath))
        {
            try
            {
                var state = JsonSerializer.Deserialize<WorkspaceState>(File.ReadAllText(statePath), ProbeJson.Pretty);
                if (state is not null)
                {
                    statePipePrefix = string.IsNullOrWhiteSpace(state.CollectorPipePrefix)
                        ? null
                        : state.CollectorPipePrefix.Trim();
                    stateRuntimePipe = string.IsNullOrWhiteSpace(state.CollectorRuntimePipe)
                        ? null
                        : state.CollectorRuntimePipe.Trim();
                    if (stateRuntimePipe is null && statePipePrefix is not null)
                    {
                        stateRuntimePipe = ProbePipeNaming.GetRuntimePipeName(statePipePrefix);
                    }
                    else if (statePipePrefix is null &&
                             ProbePipeNaming.TryExtractPrefixFromRuntimePipe(stateRuntimePipe, out var extracted))
                    {
                        statePipePrefix = extracted;
                    }
                }
            }
            catch
            {
                // Ignore malformed state; launchSettings.json can still be inspected.
            }
        }

        // 2. Scan isolated Properties/launchSettings.json files for PROBE_COLLECTOR_PIPE
        var scanRoot = Directory.Exists(Path.Combine(fullWorkspace, "src"))
            ? Path.Combine(fullWorkspace, "src")
            : fullWorkspace;

        foreach (var launchFile in EnumerateLaunchSettingsFiles(scanRoot))
        {
            ReadLaunchSettingsPipes(fullWorkspace, launchFile, entries, warnings);
        }

        // 3. Determine unambiguous workspace pipe setting (preferring Probe.NET launch profiles when present)
        var probeEntries = entries.Where(e => e.IsProbeProfile).ToList();
        var primaryEntries = probeEntries.Count > 0 ? probeEntries : entries;

        string? resolvedRuntimePipe = null;
        string? resolvedPipePrefix = null;
        var hasConflict = false;

        if (primaryEntries.Count > 0)
        {
            var distinctPrimary = primaryEntries
                .Select(e => e.RuntimePipeName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (distinctPrimary.Count == 1)
            {
                resolvedRuntimePipe = distinctPrimary[0];
                if (ProbePipeNaming.TryExtractPrefixFromRuntimePipe(resolvedRuntimePipe, out var extracted))
                {
                    resolvedPipePrefix = extracted;
                }
                else
                {
                    warnings.Add(
                        $"Workspace '{fullWorkspace}' launch profile configures PROBE_COLLECTOR_PIPE='{resolvedRuntimePipe}', " +
                        $"which does not end with '{ProbePipeNaming.RuntimePipeSuffix}'. The Probe.NET collector listens on '<prefix>{ProbePipeNaming.RuntimePipeSuffix}', " +
                        "so processes launched with this profile will not connect unless PROBE_COLLECTOR_PIPE matches '<prefix>-runtime'.");
                }

                // Check if non-Probe profiles in the same workspace disagree
                var otherDisagreeing = entries
                    .Where(e => !e.IsProbeProfile && !string.Equals(e.RuntimePipeName, resolvedRuntimePipe, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (otherDisagreeing.Count > 0)
                {
                    var details = string.Join(", ", otherDisagreeing.Select(e => $"{e.RelativePath} [{e.ProfileName}]='{e.RuntimePipeName}'"));
                    warnings.Add(
                        $"Additional launch profile(s) in workspace '{fullWorkspace}' define a different PROBE_COLLECTOR_PIPE than '{resolvedRuntimePipe}': {details}.");
                }

                // Check if workspace-state.json disagrees with launchSettings.json
                if (!string.IsNullOrWhiteSpace(stateRuntimePipe) &&
                    !string.Equals(stateRuntimePipe, resolvedRuntimePipe, StringComparison.OrdinalIgnoreCase))
                {
                    warnings.Add(
                        $"Workspace launchSettings.json PROBE_COLLECTOR_PIPE ('{resolvedRuntimePipe}') differs from workspace-state.json ('{stateRuntimePipe}'). " +
                        "Using launchSettings.json value.");
                }
            }
            else
            {
                hasConflict = true;
                var details = string.Join(", ", primaryEntries.Select(e => $"{e.RelativePath} [{e.ProfileName}]='{e.RuntimePipeName}'"));
                warnings.Add(
                    $"Conflicting PROBE_COLLECTOR_PIPE values found in workspace '{fullWorkspace}': {details}. " +
                    $"Specify '--pipe <prefix>' explicitly or align profiles with 'probe prepare-vs --workspace \"{fullWorkspace}\" --pipe <prefix>'.");
            }
        }
        else if (!string.IsNullOrWhiteSpace(stateRuntimePipe))
        {
            resolvedRuntimePipe = stateRuntimePipe;
            resolvedPipePrefix = statePipePrefix;
        }

        return new WorkspacePipeInspection(
            fullWorkspace,
            statePipePrefix,
            stateRuntimePipe,
            entries,
            resolvedPipePrefix,
            resolvedRuntimePipe,
            hasConflict,
            warnings);
    }

    public static CollectorPipeResolution Resolve(string? explicitPipePrefix, string? workspacePath)
    {
        var hasExplicitPipe = !string.IsNullOrWhiteSpace(explicitPipePrefix);
        var hasWorkspace = !string.IsNullOrWhiteSpace(workspacePath);

        if (!hasWorkspace)
        {
            var prefix = hasExplicitPipe ? explicitPipePrefix!.Trim() : ProbePipeNaming.GetDefaultPipePrefix();
            var source = hasExplicitPipe ? "explicit" : "default";
            return new CollectorPipeResolution(
                prefix,
                ProbePipeNaming.GetControlPipeName(prefix),
                ProbePipeNaming.GetRuntimePipeName(prefix),
                source,
                WorkspacePath: null,
                WorkspaceConfiguredPipePrefix: null,
                WorkspaceConfiguredRuntimePipe: null,
                PipeMismatch: false,
                Warnings: []);
        }

        var inspection = Inspect(workspacePath!);
        var warnings = new List<string>(inspection.Warnings);

        string activePrefix;
        string pipeSource;
        if (hasExplicitPipe)
        {
            activePrefix = explicitPipePrefix!.Trim();
            pipeSource = "explicit";
        }
        else if (!string.IsNullOrWhiteSpace(inspection.ResolvedPipePrefix))
        {
            activePrefix = inspection.ResolvedPipePrefix;
            pipeSource = "workspace";
        }
        else if (!string.IsNullOrWhiteSpace(inspection.StatePipePrefix))
        {
            activePrefix = inspection.StatePipePrefix;
            pipeSource = "workspace";
        }
        else
        {
            activePrefix = ProbePipeNaming.GetDefaultPipePrefix();
            pipeSource = "default";
        }

        var controlPipe = ProbePipeNaming.GetControlPipeName(activePrefix);
        var runtimePipe = ProbePipeNaming.GetRuntimePipeName(activePrefix);

        var mismatch = EvaluateMismatch(inspection, activePrefix, runtimePipe, pipeSource, warnings);

        return new CollectorPipeResolution(
            activePrefix,
            controlPipe,
            runtimePipe,
            pipeSource,
            inspection.WorkspacePath,
            inspection.ResolvedPipePrefix,
            inspection.ResolvedRuntimePipe,
            mismatch,
            warnings);
    }

    public static (string? ConfiguredPrefix, string? ConfiguredRuntimePipe, bool PipeMismatch, List<string> Warnings) ValidateAgainstRuntimePipe(
        string workspacePath,
        string activePipePrefix,
        string activeRuntimePipe,
        string pipeSource)
    {
        var inspection = Inspect(workspacePath);
        var warnings = new List<string>(inspection.Warnings);
        var mismatch = EvaluateMismatch(inspection, activePipePrefix, activeRuntimePipe, pipeSource, warnings);
        return (inspection.ResolvedPipePrefix, inspection.ResolvedRuntimePipe, mismatch, warnings);
    }

    private static bool EvaluateMismatch(
        WorkspacePipeInspection inspection,
        string activePrefix,
        string activeRuntimePipe,
        string pipeSource,
        List<string> warnings)
    {
        var mismatch = false;

        if (inspection.HasConflictingProfiles)
        {
            mismatch = true;
            var disagreeing = inspection.LaunchProfilePipes
                .Where(e => !string.Equals(e.RuntimePipeName, activeRuntimePipe, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (disagreeing.Count > 0)
            {
                var details = string.Join(", ", disagreeing.Select(e => $"{e.RelativePath} [{e.ProfileName}]='{e.RuntimePipeName}'"));
                warnings.Add(
                    $"Pipe mismatch: collector is using runtime pipe '{activeRuntimePipe}' (prefix '{activePrefix}', source '{pipeSource}'), " +
                    $"which does not match workspace launch profile(s): {details}.");
            }
            return mismatch;
        }

        if (!string.IsNullOrWhiteSpace(inspection.ResolvedRuntimePipe) &&
            !string.Equals(inspection.ResolvedRuntimePipe, activeRuntimePipe, StringComparison.OrdinalIgnoreCase))
        {
            mismatch = true;
            var sourceDesc = BuildWorkspacePipeSourceDescription(inspection);
            var suggestion = !string.IsNullOrWhiteSpace(inspection.ResolvedPipePrefix)
                ? $"Omit '--pipe', pass '--pipe {inspection.ResolvedPipePrefix}', or re-run 'probe prepare-vs --workspace \"{inspection.WorkspacePath}\" --pipe {activePrefix}'."
                : $"Re-run 'probe prepare-vs --workspace \"{inspection.WorkspacePath}\" --pipe {activePrefix}' so PROBE_COLLECTOR_PIPE matches '{activeRuntimePipe}'.";

            warnings.Add(
                $"Pipe mismatch: collector is using runtime pipe '{activeRuntimePipe}' (prefix '{activePrefix}', source '{pipeSource}'), " +
                $"but workspace '{inspection.WorkspacePath}' configures PROBE_COLLECTOR_PIPE='{inspection.ResolvedRuntimePipe}' ({sourceDesc}). " +
                $"Processes launched with that profile will not connect to this collector. {suggestion}");
        }

        return mismatch;
    }

    private static string BuildWorkspacePipeSourceDescription(WorkspacePipeInspection inspection)
    {
        var matching = inspection.LaunchProfilePipes
            .Where(e => string.Equals(e.RuntimePipeName, inspection.ResolvedRuntimePipe, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (matching.Count > 0)
        {
            return string.Join(", ", matching.Select(e => $"{e.RelativePath} [{e.ProfileName}]"));
        }

        return "workspace-state.json";
    }

    private static IEnumerable<string> EnumerateLaunchSettingsFiles(string rootDir)
    {
        if (!Directory.Exists(rootDir))
        {
            yield break;
        }

        var stack = new Stack<string>();
        stack.Push(rootDir);

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            IEnumerable<string> subDirs;
            try
            {
                subDirs = Directory.EnumerateDirectories(current);
            }
            catch
            {
                continue;
            }

            foreach (var sub in subDirs)
            {
                var name = Path.GetFileName(sub);
                if (SkippedDirectories.Contains(name))
                {
                    continue;
                }

                if (string.Equals(name, "Properties", StringComparison.OrdinalIgnoreCase))
                {
                    var candidate = Path.Combine(sub, "launchSettings.json");
                    if (File.Exists(candidate))
                    {
                        yield return candidate;
                    }
                    continue;
                }

                stack.Push(sub);
            }
        }
    }

    private static void ReadLaunchSettingsPipes(
        string workspaceRoot,
        string launchSettingsPath,
        List<LaunchProfilePipeEntry> entries,
        List<string> warnings)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(launchSettingsPath), LenientJsonOptions);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !TryGetPropertyIgnoreCase(doc.RootElement, "profiles", out var profiles) ||
                profiles.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            var relPath = Path.GetRelativePath(workspaceRoot, launchSettingsPath).Replace('\\', '/');

            foreach (var profile in profiles.EnumerateObject())
            {
                if (profile.Value.ValueKind != JsonValueKind.Object ||
                    !TryGetPropertyIgnoreCase(profile.Value, "environmentVariables", out var envVars) ||
                    envVars.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (TryGetPropertyIgnoreCase(envVars, "PROBE_COLLECTOR_PIPE", out var pipeElem) &&
                    pipeElem.ValueKind == JsonValueKind.String)
                {
                    var val = pipeElem.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(val))
                    {
                        var isProbeProfile = string.Equals(
                            profile.Name,
                            VisualStudioWorkflowPreparer.LaunchProfileName,
                            StringComparison.OrdinalIgnoreCase);

                        entries.Add(new LaunchProfilePipeEntry(
                            launchSettingsPath,
                            relPath,
                            profile.Name,
                            val,
                            isProbeProfile));
                    }
                }
            }
        }
        catch (Exception ex)
        {
            var relPath = Path.GetRelativePath(workspaceRoot, launchSettingsPath).Replace('\\', '/');
            warnings.Add($"Failed to parse launch profile '{relPath}' while inspecting PROBE_COLLECTOR_PIPE: {ex.Message}");
        }
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value))
        {
            return true;
        }

        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }
}
