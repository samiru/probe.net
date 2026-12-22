using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Build.Locator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Text;

namespace Probe.Roslyn;

public sealed class LoadedWorkspace : IDisposable
{
    public LoadedWorkspace(
        Workspace workspace,
        string entryPath,
        IReadOnlyList<Project> projects,
        IReadOnlyList<string> diagnostics,
        bool usedFallbackLoader = false)
    {
        Workspace = workspace;
        EntryPath = entryPath;
        Projects = projects;
        Diagnostics = diagnostics;
        UsedFallbackLoader = usedFallbackLoader;
    }

    public Workspace Workspace { get; }
    public string EntryPath { get; }
    public IReadOnlyList<Project> Projects { get; }
    public IReadOnlyList<string> Diagnostics { get; }
    public bool UsedFallbackLoader { get; }

    public void Dispose() => Workspace.Dispose();
}

public static partial class MsBuildWorkspaceLoader
{
    private static readonly object RegistrationLock = new();
    private static bool _registered;

    [GeneratedRegex(@"Project\(""\{[^}]+\}""\)\s*=\s*""([^""]+)"",\s*""([^""]+\.csproj)""")]
    private static partial Regex SlnProjectRegex();

    public static void EnsureMsBuildRegistered()
    {
        if (_registered)
        {
            return;
        }

        lock (RegistrationLock)
        {
            if (_registered)
            {
                return;
            }

            if (!MSBuildLocator.IsRegistered)
            {
                var instances = MSBuildLocator.QueryVisualStudioInstances().ToList();
                if (instances.Count > 0)
                {
                    var selected = instances
                        .OrderByDescending(i => i.Version)
                        .First();
                    MSBuildLocator.RegisterInstance(selected);
                }
                else
                {
                    MSBuildLocator.RegisterDefaults();
                }
            }

            _registered = true;
        }
    }

    public static async Task<LoadedWorkspace> OpenAsync(string solutionOrProjectPath, CancellationToken cancellationToken = default)
    {
        EnsureMsBuildRegistered();

        var fullPath = Path.GetFullPath(solutionOrProjectPath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"Solution or project not found: '{fullPath}'.", fullPath);
        }

        var diagnostics = new List<string>();
        var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Configuration"] = "Debug"
        };

        var workspace = MSBuildWorkspace.Create(properties);
        workspace.RegisterWorkspaceFailedHandler(args =>
        {
            diagnostics.Add($"[{args.Diagnostic.Kind}] {args.Diagnostic.Message}");
        });

        try
        {
            var ext = Path.GetExtension(fullPath);
            if (ext.Equals(".csproj", StringComparison.OrdinalIgnoreCase))
            {
                var project = await workspace.OpenProjectAsync(fullPath, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                return new LoadedWorkspace(workspace, fullPath, [project], diagnostics);
            }

            var solution = await workspace.OpenSolutionAsync(fullPath, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            var csharpProjects = solution.Projects
                .Where(p => string.Equals(p.Language, LanguageNames.CSharp, StringComparison.OrdinalIgnoreCase))
                .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            return new LoadedWorkspace(workspace, fullPath, csharpProjects, diagnostics);
        }
        catch (UnauthorizedAccessException ex)
        {
            workspace.Dispose();
            diagnostics.Add($"[Fallback] MSBuildWorkspace out-of-process BuildHost pipe unavailable ({ex.Message}); falling back to direct AdhocWorkspace project loader.");
            return OpenWithAdhocFallback(fullPath, diagnostics);
        }
        catch
        {
            workspace.Dispose();
            throw;
        }
    }

    private static LoadedWorkspace OpenWithAdhocFallback(string fullPath, List<string> diagnostics)
    {
        var adhoc = new AdhocWorkspace();
        try
        {
            var projectPaths = DiscoverProjectPaths(fullPath);
            var baseRefs = CollectFrameworkMetadataReferences();
            var projectIds = new Dictionary<string, ProjectId>(StringComparer.OrdinalIgnoreCase);
            var parsedProjects = new List<(string Path, ProjectId Id, XDocument Doc, string Sdk, string AssemblyName, bool ImplicitUsings, bool Nullable, bool AllowUnsafe, List<string> ProjectRefs)>();

            // First pass: parse all csproj metadata and assign ProjectIds (including transitive ProjectReferences)
            var queue = new Queue<string>(projectPaths);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            while (queue.Count > 0)
            {
                var projPath = Path.GetFullPath(queue.Dequeue());
                if (!seen.Add(projPath) || !File.Exists(projPath))
                {
                    continue;
                }

                var doc = XDocument.Load(projPath);
                var root = doc.Root!;
                var sdk = (string?)root.Attribute("Sdk") ?? "Microsoft.NET.Sdk";
                var name = Path.GetFileNameWithoutExtension(projPath);
                var assemblyName = GetPropertyValue(doc, "AssemblyName") ?? name;
                var implicitUsings = !string.Equals(GetPropertyValue(doc, "ImplicitUsings"), "disable", StringComparison.OrdinalIgnoreCase);
                var nullable = !string.Equals(GetPropertyValue(doc, "Nullable"), "disable", StringComparison.OrdinalIgnoreCase);
                var allowUnsafe = string.Equals(GetPropertyValue(doc, "AllowUnsafeBlocks"), "true", StringComparison.OrdinalIgnoreCase);

                var projDir = Path.GetDirectoryName(projPath)!;
                var projRefs = root.Descendants()
                    .Where(e => e.Name.LocalName == "ProjectReference")
                    .Select(e => (string?)e.Attribute("Include"))
                    .Where(v => !string.IsNullOrWhiteSpace(v))
                    .Select(v => Path.GetFullPath(Path.Combine(projDir, v!.Replace('\\', Path.DirectorySeparatorChar))))
                    .ToList();

                foreach (var r in projRefs)
                {
                    if (!seen.Contains(r))
                    {
                        queue.Enqueue(r);
                    }
                }

                var id = ProjectId.CreateNewId(name);
                projectIds[projPath] = id;
                parsedProjects.Add((projPath, id, doc, sdk, assemblyName, implicitUsings, nullable, allowUnsafe, projRefs));
            }

            // Second pass: add projects to AdhocWorkspace
            foreach (var p in parsedProjects)
            {
                var projName = Path.GetFileNameWithoutExtension(p.Path);
                var projDir = Path.GetDirectoryName(p.Path)!;
                var isWeb = p.Sdk.Contains("Web", StringComparison.OrdinalIgnoreCase);

                var refs = new List<MetadataReference>(baseRefs);
                if (isWeb)
                {
                    refs.AddRange(CollectAspNetCoreMetadataReferences());
                }

                // Include any explicit HintPath DLL references
                foreach (var hint in p.Doc.Root!.Descendants().Where(e => e.Name.LocalName == "HintPath"))
                {
                    var dllPath = Path.GetFullPath(Path.Combine(projDir, hint.Value.Trim().Replace('\\', Path.DirectorySeparatorChar)));
                    if (File.Exists(dllPath))
                    {
                        refs.Add(MetadataReference.CreateFromFile(dllPath));
                    }
                }

                // Also include any assemblies already compiled in bin/Debug if present (for NuGet package refs)
                var binDebug = Path.Combine(projDir, "bin", "Debug");
                if (Directory.Exists(binDebug))
                {
                    var existingNames = refs
                        .OfType<PortableExecutableReference>()
                        .Select(r => Path.GetFileName(r.FilePath))
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);

                    foreach (var dll in Directory.EnumerateFiles(binDebug, "*.dll", SearchOption.AllDirectories))
                    {
                        var fileName = Path.GetFileName(dll);
                        if (string.Equals(fileName, $"{p.AssemblyName}.dll", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                        if (existingNames.Add(fileName))
                        {
                            try { refs.Add(MetadataReference.CreateFromFile(dll)); } catch { }
                        }
                    }
                }

                var compOptions = new CSharpCompilationOptions(
                    OutputKind.DynamicallyLinkedLibrary,
                    allowUnsafe: p.AllowUnsafe,
                    nullableContextOptions: p.Nullable ? NullableContextOptions.Enable : NullableContextOptions.Disable);

                var parseOptions = CSharpParseOptions.Default
                    .WithLanguageVersion(LanguageVersion.Latest)
                    .WithPreprocessorSymbols("DEBUG", "TRACE");

                var projInfo = ProjectInfo.Create(
                    p.Id,
                    VersionStamp.Create(),
                    projName,
                    p.AssemblyName,
                    LanguageNames.CSharp,
                    filePath: p.Path,
                    compilationOptions: compOptions,
                    parseOptions: parseOptions,
                    metadataReferences: refs);

                adhoc.AddProject(projInfo);
            }

            // Third pass: wire ProjectReferences and add .cs documents
            foreach (var p in parsedProjects)
            {
                var projDir = Path.GetDirectoryName(p.Path)!;
                foreach (var refPath in p.ProjectRefs)
                {
                    if (projectIds.TryGetValue(refPath, out var refId))
                    {
                        adhoc.TryApplyChanges(adhoc.CurrentSolution.AddProjectReference(p.Id, new ProjectReference(refId)));
                    }
                }

                // Add implicit global usings when enabled
                if (p.ImplicitUsings)
                {
                    var isWeb = p.Sdk.Contains("Web", StringComparison.OrdinalIgnoreCase);
                    var globalUsings = BuildImplicitGlobalUsings(isWeb);
                    var guId = DocumentId.CreateNewId(p.Id, "Probe.ImplicitGlobalUsings.g.cs");
                    var guInfo = DocumentInfo.Create(
                        guId,
                        "Probe.ImplicitGlobalUsings.g.cs",
                        loader: TextLoader.From(TextAndVersion.Create(SourceText.From(globalUsings), VersionStamp.Create())),
                        filePath: Path.Combine(projDir, "obj", "Probe.ImplicitGlobalUsings.g.cs"));
                    adhoc.AddDocument(guInfo);
                }

                foreach (var csFile in EnumerateProjectSourceFiles(projDir))
                {
                    var text = File.ReadAllText(csFile);
                    var docId = DocumentId.CreateNewId(p.Id, Path.GetFileName(csFile));
                    var docInfo = DocumentInfo.Create(
                        docId,
                        Path.GetFileName(csFile),
                        loader: TextLoader.From(TextAndVersion.Create(SourceText.From(text), VersionStamp.Create(), csFile)),
                        filePath: csFile);
                    adhoc.AddDocument(docInfo);
                }
            }

            // Return only the projects explicitly in the target entry (or all if csproj)
            var entrySet = projectPaths.Select(Path.GetFullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var projects = adhoc.CurrentSolution.Projects
                .Where(proj => proj.FilePath is not null && entrySet.Contains(Path.GetFullPath(proj.FilePath)))
                .OrderBy(proj => proj.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            return new LoadedWorkspace(adhoc, fullPath, projects, diagnostics, usedFallbackLoader: true);
        }
        catch
        {
            adhoc.Dispose();
            throw;
        }
    }

    private static List<string> DiscoverProjectPaths(string fullPath)
    {
        if (Path.GetExtension(fullPath).Equals(".csproj", StringComparison.OrdinalIgnoreCase))
        {
            return [fullPath];
        }

        var slnDir = Path.GetDirectoryName(fullPath)!;
        var text = File.ReadAllText(fullPath);
        var list = new List<string>();

        if (Path.GetExtension(fullPath).Equals(".slnx", StringComparison.OrdinalIgnoreCase))
        {
            var doc = XDocument.Parse(text);
            foreach (var elem in doc.Descendants().Where(e => e.Name.LocalName == "Project"))
            {
                var rel = (string?)elem.Attribute("Path");
                if (!string.IsNullOrWhiteSpace(rel) && rel.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                {
                    list.Add(Path.GetFullPath(Path.Combine(slnDir, rel.Replace('\\', Path.DirectorySeparatorChar))));
                }
            }
            return list;
        }

        foreach (Match m in SlnProjectRegex().Matches(text))
        {
            var rel = m.Groups[2].Value;
            list.Add(Path.GetFullPath(Path.Combine(slnDir, rel.Replace('\\', Path.DirectorySeparatorChar))));
        }

        return list;
    }

    private static IEnumerable<string> EnumerateProjectSourceFiles(string projectDir)
    {
        var stack = new Stack<string>();
        stack.Push(projectDir);

        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            foreach (var file in Directory.EnumerateFiles(dir, "*.cs"))
            {
                yield return file;
            }

            foreach (var sub in Directory.EnumerateDirectories(dir))
            {
                var name = Path.GetFileName(sub);
                if (name.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("obj", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals(".git", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                stack.Push(sub);
            }
        }
    }

    private static string? GetPropertyValue(XDocument doc, string name) =>
        doc.Root?.Descendants().FirstOrDefault(e => e.Name.LocalName == name)?.Value.Trim();

    private static string BuildImplicitGlobalUsings(bool isWeb)
    {
        var lines = new List<string>
        {
            "global using System;",
            "global using System.Collections.Generic;",
            "global using System.IO;",
            "global using System.Linq;",
            "global using System.Net.Http;",
            "global using System.Threading;",
            "global using System.Threading.Tasks;"
        };

        if (isWeb)
        {
            lines.AddRange([
                "global using System.Net.Http.Json;",
                "global using Microsoft.AspNetCore.Builder;",
                "global using Microsoft.AspNetCore.Hosting;",
                "global using Microsoft.AspNetCore.Http;",
                "global using Microsoft.AspNetCore.Routing;",
                "global using Microsoft.Extensions.Configuration;",
                "global using Microsoft.Extensions.DependencyInjection;",
                "global using Microsoft.Extensions.Hosting;",
                "global using Microsoft.Extensions.Logging;"
            ]);
        }

        return string.Join("\r\n", lines) + "\r\n";
    }

    private static List<MetadataReference> CollectFrameworkMetadataReferences()
    {
        var refs = new List<MetadataReference>();
        var trusted = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))?
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries) ?? [];

        foreach (var path in trusted)
        {
            var fileName = Path.GetFileName(path);
            if (fileName.StartsWith("System.", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("netstandard.dll", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("mscorlib.dll", StringComparison.OrdinalIgnoreCase))
            {
                refs.Add(MetadataReference.CreateFromFile(path));
            }
        }

        return refs;
    }

    private static List<MetadataReference> CollectAspNetCoreMetadataReferences()
    {
        var refs = new List<MetadataReference>();
        var dotnetRoot = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(typeof(object).Assembly.Location)));
        if (string.IsNullOrWhiteSpace(dotnetRoot))
        {
            return refs;
        }

        var aspNetRefRoot = Path.Combine(dotnetRoot, "packs", "Microsoft.AspNetCore.App.Ref");
        if (!Directory.Exists(aspNetRefRoot))
        {
            return refs;
        }

        var latestVersionDir = Directory.EnumerateDirectories(aspNetRefRoot)
            .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();

        if (latestVersionDir is null)
        {
            return refs;
        }

        var refDir = Directory.EnumerateDirectories(Path.Combine(latestVersionDir, "ref"))
            .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();

        if (refDir is null)
        {
            return refs;
        }

        foreach (var dll in Directory.EnumerateFiles(refDir, "*.dll"))
        {
            refs.Add(MetadataReference.CreateFromFile(dll));
        }

        return refs;
    }
}
