using System.Diagnostics;
using System.Text.Json;
using System.Xml.Linq;
using Probe.Core.Json;
using Probe.Core.Manifest;
using Probe.Core.Planning;
using Probe.Core.Safety;
using Probe.Roslyn;

namespace Probe.Build;

public static class ProbePaths
{
    public static string GetDataRoot()
    {
        var overrideRoot = Environment.GetEnvironmentVariable("PROBE_HOME");
        if (!string.IsNullOrWhiteSpace(overrideRoot))
        {
            Directory.CreateDirectory(overrideRoot);
            return Path.GetFullPath(overrideRoot);
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            var candidate = Path.Combine(localAppData, "probe-net");
            try
            {
                Directory.CreateDirectory(candidate);
                var probeFile = Path.Combine(candidate, ".write-check");
                File.WriteAllText(probeFile, "ok");
                File.Delete(probeFile);
                return candidate;
            }
            catch
            {
                // Fall back to temp directory in restricted environments.
            }
        }

        var fallback = Path.Combine(Path.GetTempPath(), "probe-net");
        Directory.CreateDirectory(fallback);
        return fallback;
    }

    public static string GetWorkspacesRoot() => Path.Combine(GetDataRoot(), "workspaces");
    public static string GetSessionsRoot() => Path.Combine(GetDataRoot(), "sessions");
}

public sealed record InstrumentWorkspaceResult(
    WorkspaceState State,
    ProbeManifest Manifest,
    List<string> Warnings,
    List<string> CompilationErrors);

public sealed record IsolatedBuildResult(
    bool Succeeded,
    int ExitCode,
    string StandardOutput,
    string StandardError,
    WorkspaceState State,
    List<StaleFileEntry> StaleFiles);

public sealed class IsolatedWorkspaceBuilder
{
    private static readonly HashSet<string> ExcludedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "bin", "obj", ".vs", ".idea", ".probe", "TestResults", "node_modules"
    };

    private static readonly string[] AncestorBuildFiles =
    [
        "Directory.Build.props",
        "Directory.Build.targets",
        "Directory.Packages.props",
        "global.json",
        "NuGet.Config",
        "nuget.config"
    ];

    public async Task<InstrumentWorkspaceResult> CreateInstrumentedWorkspaceAsync(
        string planPath,
        string? workspacePath = null,
        CancellationToken cancellationToken = default)
    {
        var fullPlanPath = Path.GetFullPath(planPath);
        var planText = await File.ReadAllTextAsync(fullPlanPath, cancellationToken).ConfigureAwait(false);
        var plan = JsonSerializer.Deserialize<InstrumentationPlan>(planText, ProbeJson.Pretty)
            ?? throw new InvalidOperationException($"Failed to parse instrumentation plan '{fullPlanPath}'.");

        var planDir = Path.GetDirectoryName(fullPlanPath) ?? Environment.CurrentDirectory;
        var validation = PlanValidator.Validate(plan, planDir);
        if (!validation.IsValid)
        {
            throw new InvalidOperationException("Invalid instrumentation plan: " + string.Join("; ", validation.Errors));
        }

        var policy = WorkspacePathPolicy.Default;
        var sessionCheck = policy.ValidateSessionIdentifier(plan.Session);
        if (!sessionCheck.IsAllowed)
        {
            throw new WorkspaceSafetyException(sessionCheck.ReasonCode!, sessionCheck.Reason!);
        }

        var planSha = ChecksumUtility.ComputeSha256(planText);
        var solutionPath = RoslynInstrumentationEngine.ResolveSolutionPath(plan.Solution, planDir);
        _ = Path.GetDirectoryName(solutionPath)
            ?? throw new InvalidOperationException($"Cannot determine directory of '{solutionPath}'.");

        var engine = new RoslynInstrumentationEngine();
        var rewriteResult = await engine.RewriteSolutionAsync(
            plan,
            solutionPath,
            planSha,
            verifyCompilation: true,
            cancellationToken).ConfigureAwait(false);

        if (rewriteResult.CompilationErrors.Count > 0)
        {
            var failedState = new WorkspaceState
            {
                Session = plan.Session,
                OriginalSolutionPath = solutionPath,
                PlanPath = fullPlanPath,
                PlanSha256 = planSha
            };
            return new InstrumentWorkspaceResult(failedState, rewriteResult.Manifest, rewriteResult.Warnings, rewriteResult.CompilationErrors);
        }

        // 1. Compute full source copy root BEFORE touching any destination directory!
        var allPaths = new List<string> { solutionPath };
        allPaths.AddRange(rewriteResult.RewrittenDocuments.Select(d => d.ProjectFilePath).Where(p => !string.IsNullOrWhiteSpace(p)));
        allPaths.AddRange(rewriteResult.RewrittenDocuments.Select(d => d.OriginalFilePath).Where(p => !string.IsNullOrWhiteSpace(p)));
        var copyRoot = FindCommonDirectory(allPaths);

        // 2. Resolve target workspace path and validate against safety & ownership policy BEFORE any write/delete!
        var managedRoots = new[]
        {
            ProbePaths.GetDataRoot(),
            ProbePaths.GetWorkspacesRoot(),
            ProbePaths.GetSessionsRoot()
        };

        var targetWorkspace = string.IsNullOrWhiteSpace(workspacePath)
            ? Path.Combine(ProbePaths.GetWorkspacesRoot(), plan.Session)
            : policy.NormalizePath(workspacePath);

        var destValidation = policy.ValidateForWorkspaceCreation(targetWorkspace, copyRoot, managedRoots);
        if (!destValidation.IsAllowed)
        {
            throw new WorkspaceSafetyException(destValidation.ReasonCode!, destValidation.Reason!);
        }

        var targetParent = Path.GetDirectoryName(targetWorkspace)
            ?? throw new WorkspaceSafetyException("InvalidPath", $"Cannot determine parent directory of '{targetWorkspace}'.");
        Directory.CreateDirectory(targetParent);

        // 3. Stage the replacement in a fresh sibling directory so a failed preparation retains
        //    the previous usable workspace intact.
        var stagingWorkspace = Path.Combine(targetParent, $".probe-staging-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingWorkspace);

        try
        {
            var isolatedSrcRoot = Path.Combine(stagingWorkspace, "src");
            CopyDirectoryFiltered(copyRoot, isolatedSrcRoot);

            // Copy ancestor build configuration files (Directory.Build.props, etc.) into stagingWorkspace root
            CopyAncestorBuildFiles(copyRoot, stagingWorkspace);

            // Copy Probe.Runtime assembly into staging workspace
            var runtimeDir = Path.Combine(stagingWorkspace, "_probe_runtime");
            Directory.CreateDirectory(runtimeDir);
            var runtimeSourceDll = typeof(Probe.Runtime.ProbeScope).Assembly.Location;
            var runtimeTargetDll = Path.Combine(runtimeDir, Path.GetFileName(runtimeSourceDll));
            File.Copy(runtimeSourceDll, runtimeTargetDll, overwrite: true);

            var runtimeSourcePdb = Path.ChangeExtension(runtimeSourceDll, ".pdb");
            if (File.Exists(runtimeSourcePdb))
            {
                File.Copy(runtimeSourcePdb, Path.Combine(runtimeDir, Path.GetFileName(runtimeSourcePdb)), overwrite: true);
            }

            // Write rewritten source files into staging workspace
            var instrumentedProjectPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var instrumentedProjectNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var doc in rewriteResult.RewrittenDocuments)
            {
                if (string.IsNullOrWhiteSpace(doc.OriginalFilePath))
                {
                    continue;
                }

                var relSource = Path.GetRelativePath(copyRoot, doc.OriginalFilePath);
                var targetFile = Path.Combine(isolatedSrcRoot, relSource);
                var targetDir = Path.GetDirectoryName(targetFile);
                if (!string.IsNullOrEmpty(targetDir))
                {
                    Directory.CreateDirectory(targetDir);
                }

                await File.WriteAllTextAsync(targetFile, doc.RewrittenSourceText, cancellationToken).ConfigureAwait(false);

                if (!string.IsNullOrWhiteSpace(doc.ProjectFilePath))
                {
                    var relProj = Path.GetRelativePath(copyRoot, doc.ProjectFilePath);
                    instrumentedProjectPaths.Add(Path.Combine(isolatedSrcRoot, relProj));
                    instrumentedProjectNames.Add(doc.ProjectName);
                }
            }

            // Inject Probe.Runtime reference into each instrumented project (uses relative HintPath so moving staging->target stays valid!)
            foreach (var projPath in instrumentedProjectPaths)
            {
                if (File.Exists(projPath))
                {
                    InjectProbeRuntimeReference(projPath, runtimeTargetDll);
                }
            }

            // Record final target paths (post-swap) in manifest, ownership marker, and workspace-state.json
            var finalIsolatedSrcRoot = Path.Combine(targetWorkspace, "src");
            var isolatedSolutionPath = Path.Combine(finalIsolatedSrcRoot, Path.GetRelativePath(copyRoot, solutionPath));
            var finalManifestPath = Path.Combine(targetWorkspace, "probe-manifest.json");

            await File.WriteAllTextAsync(
                Path.Combine(stagingWorkspace, "probe-manifest.json"),
                JsonSerializer.Serialize(rewriteResult.Manifest, ProbeJson.Pretty),
                cancellationToken).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(stagingWorkspace, "plan.json"), planText, cancellationToken).ConfigureAwait(false);

            var state = new WorkspaceState
            {
                Session = plan.Session,
                WorkspacePath = targetWorkspace,
                OriginalSolutionPath = solutionPath,
                IsolatedSolutionPath = isolatedSolutionPath,
                ManifestPath = finalManifestPath,
                PlanPath = fullPlanPath,
                PlanSha256 = planSha,
                InstrumentedUtc = DateTime.UtcNow,
                InstrumentedProjects = instrumentedProjectNames.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList()
            };

            await File.WriteAllTextAsync(
                Path.Combine(stagingWorkspace, "workspace-state.json"),
                JsonSerializer.Serialize(state, ProbeJson.Pretty),
                cancellationToken).ConfigureAwait(false);

            var ownershipMarker = new WorkspaceOwnershipMarker
            {
                Kind = WorkspaceOwnershipMarker.WorkspaceKind,
                SchemaVersion = 1,
                Id = Guid.NewGuid().ToString("N"),
                Session = plan.Session,
                CanonicalPath = targetWorkspace,
                CreatedUtc = DateTime.UtcNow,
                OriginalSolutionPath = solutionPath
            };

            await File.WriteAllTextAsync(
                Path.Combine(stagingWorkspace, WorkspaceOwnershipMarker.WorkspaceFileName),
                JsonSerializer.Serialize(ownershipMarker, ProbeJson.Pretty),
                cancellationToken).ConfigureAwait(false);

            // 4. Atomic-style swap: move existing owned workspace to temporary backup, move staging to target, delete backup.
            string? backupWorkspace = null;
            if (Directory.Exists(targetWorkspace))
            {
                backupWorkspace = Path.Combine(targetParent, $".probe-backup-{Guid.NewGuid():N}");
                Directory.Move(targetWorkspace, backupWorkspace);
            }

            try
            {
                Directory.Move(stagingWorkspace, targetWorkspace);
            }
            catch
            {
                // Restore previous workspace on swap failure
                if (backupWorkspace is not null && Directory.Exists(backupWorkspace) && !Directory.Exists(targetWorkspace))
                {
                    try { Directory.Move(backupWorkspace, targetWorkspace); } catch { }
                }
                throw;
            }

            if (backupWorkspace is not null && Directory.Exists(backupWorkspace))
            {
                try { Directory.Delete(backupWorkspace, recursive: true); } catch { }
            }

            return new InstrumentWorkspaceResult(state, rewriteResult.Manifest, rewriteResult.Warnings, []);
        }
        catch
        {
            if (Directory.Exists(stagingWorkspace))
            {
                try { Directory.Delete(stagingWorkspace, recursive: true); } catch { }
            }
            throw;
        }
    }

    public static WorkspaceState LoadWorkspaceState(string workspacePath)
    {
        var statePath = Path.Combine(Path.GetFullPath(workspacePath), "workspace-state.json");
        if (!File.Exists(statePath))
        {
            throw new FileNotFoundException($"Workspace state not found at '{statePath}'. Run 'probe instrument' first.", statePath);
        }

        var json = File.ReadAllText(statePath);
        return JsonSerializer.Deserialize<WorkspaceState>(json, ProbeJson.Pretty)
            ?? throw new InvalidOperationException($"Failed to deserialize workspace state '{statePath}'.");
    }

    public async Task<IsolatedBuildResult> BuildWorkspaceAsync(
        string workspacePath,
        bool noRestore = false,
        CancellationToken cancellationToken = default)
    {
        var state = LoadWorkspaceState(workspacePath);
        var manifest = JsonSerializer.Deserialize<ProbeManifest>(
            await File.ReadAllTextAsync(state.ManifestPath, cancellationToken).ConfigureAwait(false),
            ProbeJson.Pretty) ?? new ProbeManifest();

        var staleFiles = StalenessChecker.Check(manifest);

        var args = new List<string>
        {
            "build",
            $"\"{state.IsolatedSolutionPath}\"",
            "-c", "Debug",
            "--disable-build-servers",
            "-m:1",
            "-p:UseSharedCompilation=false",
            "-p:DebugType=portable",
            "-p:DebugSymbols=true"
        };

        if (noRestore)
        {
            args.Add("--no-restore");
        }

        var psi = new ProcessStartInfo("dotnet", string.Join(' ', args))
        {
            WorkingDirectory = Path.GetDirectoryName(state.IsolatedSolutionPath) ?? state.WorkspacePath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        // Clear MSBuildLocator-injected environment variables so the child `dotnet build`
        // selects the target repository's own SDK rather than the host process's MSBuildLocator SDK.
        psi.Environment.Remove("MSBUILD_EXE_PATH");
        psi.Environment.Remove("MSBuildSDKsPath");
        psi.Environment.Remove("MSBuildExtensionsPath");
        psi.Environment.Remove("MSBuildUserExtensionsPath");
        psi.Environment.Remove("DOTNET_MSBUILD_SDK_RESOLVER_CLI_DIR");
        psi.Environment.Remove("VSToolsPath");

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start dotnet build process.");

        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        var succeeded = process.ExitCode == 0;

        state.LastBuiltUtc = DateTime.UtcNow;
        state.BuildSucceeded = succeeded;
        if (succeeded)
        {
            state.BuiltProjectOutputs = DiscoverBuiltOutputs(state);
        }

        var statePath = Path.Combine(state.WorkspacePath, "workspace-state.json");
        await File.WriteAllTextAsync(
            statePath,
            JsonSerializer.Serialize(state, ProbeJson.Pretty),
            cancellationToken).ConfigureAwait(false);

        return new IsolatedBuildResult(succeeded, process.ExitCode, stdout, stderr, state, staleFiles);
    }

    public static void InjectProbeRuntimeReference(string csprojPath, string probeRuntimeDllPath)
    {
        var doc = XDocument.Load(csprojPath, LoadOptions.PreserveWhitespace);
        var root = doc.Root ?? throw new InvalidOperationException($"Invalid project file '{csprojPath}'.");
        var ns = root.Name.Namespace;

        var alreadyPresent = root.Descendants(ns + "Reference")
            .Any(e => string.Equals((string?)e.Attribute("Include"), "Probe.Runtime", StringComparison.OrdinalIgnoreCase));

        if (alreadyPresent)
        {
            return;
        }

        var projDir = Path.GetDirectoryName(csprojPath) ?? Environment.CurrentDirectory;
        var relativeHint = Path.GetRelativePath(projDir, probeRuntimeDllPath);

        var itemGroup = new XElement(ns + "ItemGroup",
            new XAttribute("Label", "ProbeRuntimeInstrumentation"),
            new XElement(ns + "Reference",
                new XAttribute("Include", "Probe.Runtime"),
                new XElement(ns + "HintPath", relativeHint),
                new XElement(ns + "Private", "true")));

        root.Add(itemGroup);
        doc.Save(csprojPath);
    }

    private static Dictionary<string, string> DiscoverBuiltOutputs(WorkspaceState state)
    {
        var outputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var srcRoot = Path.Combine(state.WorkspacePath, "src");
        if (!Directory.Exists(srcRoot))
        {
            return outputs;
        }

        foreach (var csproj in Directory.EnumerateFiles(srcRoot, "*.csproj", SearchOption.AllDirectories))
        {
            var projName = Path.GetFileNameWithoutExtension(csproj);
            var projDir = Path.GetDirectoryName(csproj)!;
            var binDebug = Path.Combine(projDir, "bin", "Debug");
            if (!Directory.Exists(binDebug))
            {
                continue;
            }

            var dll = Directory.EnumerateFiles(binDebug, $"{projName}.dll", SearchOption.AllDirectories)
                .FirstOrDefault();
            if (dll is not null)
            {
                outputs[projName] = dll;
            }
        }

        return outputs;
    }

    private static void CopyDirectoryFiltered(string sourceDir, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);

        foreach (var file in Directory.EnumerateFiles(sourceDir))
        {
            var destFile = Path.Combine(destinationDir, Path.GetFileName(file));
            File.Copy(file, destFile, overwrite: true);
        }

        foreach (var dir in Directory.EnumerateDirectories(sourceDir))
        {
            var name = Path.GetFileName(dir);
            if (ExcludedDirectories.Contains(name))
            {
                continue;
            }

            CopyDirectoryFiltered(dir, Path.Combine(destinationDir, name));
        }
    }

    private static void CopyAncestorBuildFiles(string copyRoot, string workspaceRoot)
    {
        var current = Directory.GetParent(copyRoot);
        while (current is not null)
        {
            var isGitRoot = Directory.Exists(Path.Combine(current.FullName, ".git")) ||
                            File.Exists(Path.Combine(current.FullName, ".git"));

            foreach (var fileName in AncestorBuildFiles)
            {
                var candidate = Path.Combine(current.FullName, fileName);
                var dest = Path.Combine(workspaceRoot, fileName);
                if (File.Exists(candidate) && !File.Exists(dest))
                {
                    File.Copy(candidate, dest, overwrite: false);
                }
            }

            // Stop at the Git repository root so unrelated user-profile files are never copied.
            if (isGitRoot)
            {
                break;
            }

            current = current.Parent;
        }
    }

    private static string FindCommonDirectory(IReadOnlyList<string> paths)
    {
        var dirs = paths
            .Select(p => Directory.Exists(p) ? Path.GetFullPath(p) : Path.GetDirectoryName(Path.GetFullPath(p))!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (dirs.Count == 0)
        {
            return Environment.CurrentDirectory;
        }

        var parts = dirs[0].Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var commonLen = parts.Length;

        for (var i = 1; i < dirs.Count; i++)
        {
            var other = dirs[i].Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var max = Math.Min(commonLen, other.Length);
            var match = 0;
            while (match < max && string.Equals(parts[match], other[match], StringComparison.OrdinalIgnoreCase))
            {
                match++;
            }
            commonLen = match;
        }

        var result = string.Join(Path.DirectorySeparatorChar, parts.Take(commonLen));
        if (result.EndsWith(':'))
        {
            result += Path.DirectorySeparatorChar;
        }
        return result;
    }
}
