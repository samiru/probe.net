using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Probe.Core.Collector;
using Probe.Core.Json;
using Probe.Core.Manifest;

namespace Probe.Build;

public sealed record VisualStudioPrepResult(
    string IsolatedSolutionPath,
    string PipePrefix,
    string RuntimePipeName,
    List<string> UpdatedLaunchSettingsFiles,
    string Instructions);

/// <summary>
/// Prepares an isolated instrumented workspace for Visual Studio F5 debugging (Workflow B):
/// injects a "Probe.NET (Instrumented)" launch profile into each executable project's
/// isolated Properties/launchSettings.json without touching the original repository.
/// </summary>
public static class VisualStudioWorkflowPreparer
{
    public const string LaunchProfileName = "Probe.NET (Instrumented)";

    public static VisualStudioPrepResult PrepareForVisualStudio(
        WorkspaceState state,
        string? pipePrefix = null)
    {
        var resolvedPrefix = string.IsNullOrWhiteSpace(pipePrefix)
            ? ProbePipeNaming.GetDefaultPipePrefix()
            : pipePrefix.Trim();
        var runtimePipe = ProbePipeNaming.GetRuntimePipeName(resolvedPrefix);

        var srcRoot = Path.Combine(state.WorkspacePath, "src");
        var updatedFiles = new List<string>();

        if (Directory.Exists(srcRoot))
        {
            foreach (var csproj in Directory.EnumerateFiles(srcRoot, "*.csproj", SearchOption.AllDirectories))
            {
                if (!IsExecutableProject(csproj))
                {
                    continue;
                }

                var projDir = Path.GetDirectoryName(csproj)!;
                var propsDir = Path.Combine(projDir, "Properties");
                Directory.CreateDirectory(propsDir);
                var launchSettingsPath = Path.Combine(propsDir, "launchSettings.json");

                PatchLaunchSettings(launchSettingsPath, runtimePipe, state.ManifestPath, state.Session);
                updatedFiles.Add(launchSettingsPath);
            }
        }

        state.CollectorPipePrefix = resolvedPrefix;
        state.CollectorRuntimePipe = runtimePipe;
        if (!string.IsNullOrWhiteSpace(state.WorkspacePath) && Directory.Exists(state.WorkspacePath))
        {
            var statePath = Path.Combine(state.WorkspacePath, "workspace-state.json");
            File.WriteAllText(statePath, JsonSerializer.Serialize(state, ProbeJson.Pretty));
        }

        var instructions =
            $"1. Start collector: probe collect start --session {state.Session} --workspace \"{state.WorkspacePath}\" (auto-uses pipe '{resolvedPrefix}', or pass --pipe {resolvedPrefix})\n" +
            $"2. Open isolated solution in Visual Studio: \"{state.IsolatedSolutionPath}\"\n" +
            $"3. Select launch profile \"{LaunchProfileName}\" and press F5.\n" +
            $"4. Verify live attachment: probe collect processes --workspace \"{state.WorkspacePath}\" --json";

        return new VisualStudioPrepResult(
            state.IsolatedSolutionPath,
            resolvedPrefix,
            runtimePipe,
            updatedFiles,
            instructions);
    }

    private static bool IsExecutableProject(string csprojPath)
    {
        try
        {
            var doc = XDocument.Load(csprojPath);
            var root = doc.Root;
            if (root is null) return false;

            var sdk = (string?)root.Attribute("Sdk") ?? string.Empty;
            if (sdk.Contains("Web", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var outputType = root.Descendants()
                .FirstOrDefault(e => e.Name.LocalName == "OutputType")?
                .Value.Trim();

            return string.Equals(outputType, "Exe", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(outputType, "WinExe", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static void PatchLaunchSettings(
        string launchSettingsPath,
        string runtimePipeName,
        string manifestPath,
        string sessionName)
    {
        JsonObject rootObj;
        if (File.Exists(launchSettingsPath))
        {
            var existing = JsonNode.Parse(File.ReadAllText(launchSettingsPath)) as JsonObject;
            rootObj = existing ?? new JsonObject();
        }
        else
        {
            rootObj = new JsonObject();
        }

        var profiles = rootObj["profiles"] as JsonObject;
        if (profiles is null)
        {
            profiles = new JsonObject();
            rootObj["profiles"] = profiles;
        }

        var envVars = new JsonObject
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Development",
            ["PROBE_ENABLED"] = "1",
            ["PROBE_SESSION_ID"] = sessionName,
            ["PROBE_COLLECTOR_PIPE"] = runtimePipeName,
            ["PROBE_MANIFEST_PATH"] = manifestPath,
            ["PROBE_ACTIVITY_PROPAGATION"] = "1"
        };

        var probeProfile = new JsonObject
        {
            ["commandName"] = "Project",
            ["dotnetRunMessages"] = true,
            ["launchBrowser"] = false,
            ["environmentVariables"] = envVars
        };

        profiles[LaunchProfileName] = probeProfile;

        var serialized = rootObj.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(launchSettingsPath, serialized);
    }
}
