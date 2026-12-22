using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Probe.Core.Inspection;
using Probe.Core.Manifest;
using Probe.Core.Planning;

namespace Probe.Roslyn;

public sealed record RewrittenDocumentResult(
    string ProjectName,
    string ProjectFilePath,
    string OriginalFilePath,
    string RelativeFilePath,
    string RewrittenSourceText,
    int RewrittenMethodCount,
    List<string> CompilationDiagnostics);

public sealed record InstrumentationRewriteResult(
    ProbeManifest Manifest,
    List<RewrittenDocumentResult> RewrittenDocuments,
    List<string> Warnings,
    List<string> CompilationErrors);

public sealed class RoslynInstrumentationEngine
{
    private static readonly SymbolDisplayFormat SignatureDisplayFormat = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Omitted,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        memberOptions: SymbolDisplayMemberOptions.IncludeContainingType | SymbolDisplayMemberOptions.IncludeParameters,
        parameterOptions: SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeParamsRefOut,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes);

    public async Task<SolutionInspectionResult> InspectAsync(
        string solutionOrProjectPath,
        string? projectFilter = null,
        CancellationToken cancellationToken = default)
    {
        using var loaded = await MsBuildWorkspaceLoader.OpenAsync(solutionOrProjectPath, cancellationToken)
            .ConfigureAwait(false);

        var rootDir = Path.GetDirectoryName(loaded.EntryPath) ?? Environment.CurrentDirectory;
        var result = new SolutionInspectionResult
        {
            SolutionPath = loaded.EntryPath,
            Diagnostics = [.. loaded.Diagnostics]
        };

        foreach (var project in loaded.Projects)
        {
            if (!string.IsNullOrWhiteSpace(projectFilter) &&
                !GlobMatcher.IsMatch(project.Name, projectFilter) &&
                !string.Equals(Path.GetFullPath(project.FilePath ?? string.Empty), Path.GetFullPath(projectFilter), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var compilation = await project.GetCompilationAsync(cancellationToken).ConfigureAwait(false);
            if (compilation is null)
            {
                result.Diagnostics.Add($"Could not obtain compilation for project '{project.Name}'.");
                continue;
            }

            var projInspection = InspectCompilation(project.Name, project.AssemblyName, project.FilePath ?? string.Empty, compilation, rootDir);
            result.Projects.Add(projInspection);
        }

        return result;
    }

    public static ProjectInspection InspectCompilation(
        string projectName,
        string assemblyName,
        string projectFilePath,
        Compilation compilation,
        string rootDirectory)
    {
        var typeMap = new Dictionary<string, TypeInspection>(StringComparer.Ordinal);
        var docCount = 0;

        foreach (var tree in compilation.SyntaxTrees)
        {
            if (IsGeneratedSyntaxTree(tree))
            {
                continue;
            }

            docCount++;
            var semanticModel = compilation.GetSemanticModel(tree);
            var root = tree.GetRoot();

            foreach (var method in root.DescendantNodes().OfType<MethodDeclarationSyntax>())
            {
                var symbol = semanticModel.GetDeclaredSymbol(method);
                if (symbol is null || symbol.ContainingType is null)
                {
                    continue;
                }

                var containingType = symbol.ContainingType;
                var fullTypeName = containingType.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
                var ns = containingType.ContainingNamespace?.IsGlobalNamespace == true
                    ? string.Empty
                    : containingType.ContainingNamespace?.ToDisplayString() ?? string.Empty;

                if (!typeMap.TryGetValue(fullTypeName, out var typeInspection))
                {
                    typeInspection = new TypeInspection
                    {
                        Namespace = ns,
                        Name = containingType.Name,
                        FullName = fullTypeName
                    };
                    typeMap[fullTypeName] = typeInspection;
                }

                var lineSpan = method.GetLocation().GetLineSpan();
                var filePath = tree.FilePath ?? string.Empty;
                var relativePath = ComputeRelativePath(rootDirectory, filePath);
                var eligibility = MethodEligibilityAnalyzer.Analyze(method, semanticModel);

                typeInspection.Methods.Add(new MethodInspection
                {
                    Name = symbol.Name,
                    SymbolDisplay = $"{containingType.Name}.{symbol.Name}",
                    Signature = symbol.ToDisplayString(SignatureDisplayFormat),
                    ReturnType = symbol.ReturnType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                    IsAsync = symbol.IsAsync,
                    FilePath = filePath,
                    RelativeFilePath = relativePath,
                    StartLine = lineSpan.StartLinePosition.Line + 1,
                    EndLine = lineSpan.EndLinePosition.Line + 1,
                    Instrumentable = eligibility.Instrumentable,
                    SkipReasonCode = eligibility.SkipReasonCode,
                    SkipReason = eligibility.SkipReason,
                    AvailableProbeTypes = eligibility.AvailableProbeTypes
                });
            }
        }

        return new ProjectInspection
        {
            Name = projectName,
            AssemblyName = assemblyName,
            FilePath = projectFilePath,
            DocumentCount = docCount,
            Types = typeMap.Values.OrderBy(t => t.FullName, StringComparer.Ordinal).ToList()
        };
    }

    public async Task<PlanPreviewResult> PreviewPlanAsync(
        InstrumentationPlan plan,
        string planDirectory,
        CancellationToken cancellationToken = default)
    {
        var solutionPath = ResolveSolutionPath(plan.Solution, planDirectory);
        var rewriteResult = await RewriteSolutionAsync(plan, solutionPath, planSha256: string.Empty, verifyCompilation: false, cancellationToken)
            .ConfigureAwait(false);

        return new PlanPreviewResult
        {
            Session = plan.Session,
            SolutionPath = solutionPath,
            MatchedProbeCount = rewriteResult.Manifest.Probes.Count,
            SkippedTargetCount = rewriteResult.Manifest.Skipped.Count,
            MatchedProbes = rewriteResult.Manifest.Probes,
            SkippedTargets = rewriteResult.Manifest.Skipped,
            Warnings = rewriteResult.Warnings
        };
    }

    public async Task<InstrumentationRewriteResult> RewriteSolutionAsync(
        InstrumentationPlan plan,
        string solutionPath,
        string planSha256,
        bool verifyCompilation = true,
        CancellationToken cancellationToken = default)
    {
        using var loaded = await MsBuildWorkspaceLoader.OpenAsync(solutionPath, cancellationToken)
            .ConfigureAwait(false);

        var rootDir = Path.GetDirectoryName(loaded.EntryPath) ?? Environment.CurrentDirectory;
        var manifest = new ProbeManifest
        {
            Version = 1,
            Session = plan.Session,
            OriginalSolutionPath = loaded.EntryPath,
            CreatedUtc = DateTime.UtcNow,
            PlanSha256 = planSha256
        };

        var rewrittenDocs = new List<RewrittenDocumentResult>();
        var warnings = new List<string>(loaded.Diagnostics);
        var compilationErrors = new List<string>();
        var checksumMap = new Dictionary<string, SourceFileChecksum>(StringComparer.OrdinalIgnoreCase);

        var runtimeMetadataRef = MetadataReference.CreateFromFile(typeof(Probe.Runtime.ProbeScope).Assembly.Location);
        var probeCounter = 0;

        foreach (var project in loaded.Projects)
        {
            if (IsExcluded(project.Name, project.AssemblyName, string.Empty, string.Empty, plan.Exclude))
            {
                continue;
            }

            var compilation = await project.GetCompilationAsync(cancellationToken).ConfigureAwait(false);
            if (compilation is null)
            {
                warnings.Add($"Skipped project '{project.Name}': compilation unavailable.");
                continue;
            }

            var projectResult = RewriteCompilation(
                project.Name,
                project.AssemblyName,
                project.FilePath ?? string.Empty,
                compilation,
                plan,
                rootDir,
                runtimeMetadataRef,
                verifyCompilation,
                ref probeCounter,
                manifest,
                checksumMap);

            rewrittenDocs.AddRange(projectResult.RewrittenDocuments);
            warnings.AddRange(projectResult.Warnings);
            compilationErrors.AddRange(projectResult.CompilationErrors);
        }

        manifest.SourceChecksums = checksumMap.Values
            .OrderBy(c => c.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new InstrumentationRewriteResult(manifest, rewrittenDocs, warnings, compilationErrors);
    }

    public static (List<RewrittenDocumentResult> RewrittenDocuments, List<string> Warnings, List<string> CompilationErrors)
        RewriteCompilation(
            string projectName,
            string assemblyName,
            string projectFilePath,
            Compilation compilation,
            InstrumentationPlan plan,
            string rootDirectory,
            MetadataReference runtimeMetadataRef,
            bool verifyCompilation,
            ref int probeCounter,
            ProbeManifest manifest,
            Dictionary<string, SourceFileChecksum> checksumMap)
    {
        var rewrittenDocs = new List<RewrittenDocumentResult>();
        var warnings = new List<string>();
        var compilationErrors = new List<string>();

        var updatedCompilation = compilation;
        var syntaxTrees = compilation.SyntaxTrees
            .Where(t => !IsGeneratedSyntaxTree(t))
            .OrderBy(t => t.FilePath, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var treeReplacements = new List<(SyntaxTree OldTree, SyntaxTree NewTree, string FilePath, string RelativePath, int MethodCount)>();

        foreach (var tree in syntaxTrees)
        {
            var filePath = tree.FilePath ?? string.Empty;
            var relativePath = ComputeRelativePath(rootDirectory, filePath);

            if (IsExcluded(projectName, assemblyName, relativePath, string.Empty, plan.Exclude))
            {
                continue;
            }

            var semanticModel = compilation.GetSemanticModel(tree);
            var root = tree.GetRoot();
            var matchedSpecs = new Dictionary<MethodDeclarationSyntax, MethodInstrumentationSpec>();

            var methods = root.DescendantNodes()
                .OfType<MethodDeclarationSyntax>()
                .OrderBy(m => m.SpanStart)
                .ToList();

            string? fileSha = null;

            foreach (var method in methods)
            {
                var symbol = semanticModel.GetDeclaredSymbol(method);
                if (symbol is null || symbol.ContainingType is null)
                {
                    continue;
                }

                var containingType = symbol.ContainingType;
                var fullTypeName = containingType.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
                var ns = containingType.ContainingNamespace?.IsGlobalNamespace == true
                    ? string.Empty
                    : containingType.ContainingNamespace?.ToDisplayString() ?? string.Empty;

                if (IsExcluded(projectName, assemblyName, relativePath, fullTypeName, plan.Exclude))
                {
                    continue;
                }

                var signature = symbol.ToDisplayString(SignatureDisplayFormat);
                var lineSpan = method.GetLocation().GetLineSpan();
                var startLine = lineSpan.StartLinePosition.Line + 1;
                var endLine = lineSpan.EndLinePosition.Line + 1;

                var matchingSelectors = FindAllMatchingSelectors(
                    plan.Targets,
                    projectName,
                    assemblyName,
                    ns,
                    fullTypeName,
                    containingType.Name,
                    symbol.Name,
                    signature,
                    relativePath,
                    filePath,
                    startLine,
                    endLine);

                if (matchingSelectors.Count == 0)
                {
                    continue;
                }

                var eligibility = MethodEligibilityAnalyzer.Analyze(method, semanticModel);
                if (!eligibility.Instrumentable)
                {
                    manifest.Skipped.Add(new SkippedTarget
                    {
                        Project = projectName,
                        SymbolDisplay = signature,
                        FilePath = relativePath,
                        Line = startLine,
                        ReasonCode = eligibility.SkipReasonCode ?? "Unsupported",
                        Reason = eligibility.SkipReason ?? "Unsupported method construct."
                    });
                    continue;
                }

                fileSha ??= ChecksumUtility.ComputeSha256(tree.GetText().ToString());
                var spec = new MethodInstrumentationSpec
                {
                    Method = method,
                    Symbol = symbol,
                    ProjectName = projectName,
                    AssemblyName = assemblyName,
                    Namespace = ns,
                    FullTypeName = fullTypeName,
                    ShortTypeName = containingType.Name,
                    Signature = signature,
                    FilePath = filePath,
                    RelativeFilePath = relativePath,
                    FileSha256 = fileSha,
                    AvailableProbeTypes = eligibility.AvailableProbeTypes
                };

                foreach (var selector in matchingSelectors)
                {
                    foreach (var probeKind in selector.Probes)
                    {
                        if (!ProbeKindNames.ImplementedInCurrentPhase.Contains(probeKind))
                        {
                            manifest.Skipped.Add(new SkippedTarget
                            {
                                Project = projectName,
                                SymbolDisplay = signature,
                                FilePath = relativePath,
                                Line = startLine,
                                ReasonCode = "ProbeKindNotYetImplemented",
                                Reason = $"Probe type '{probeKind}' is scheduled for a later phase and was skipped."
                            });
                            continue;
                        }

                        spec.AddRequest(probeKind, selector.Lines, selector.ProbeId);
                    }
                }

                if (spec.RequestedKinds.Count == 0)
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(filePath) && !checksumMap.ContainsKey(filePath))
                {
                    checksumMap[filePath] = new SourceFileChecksum
                    {
                        RelativePath = relativePath,
                        OriginalPath = filePath,
                        Sha256 = fileSha
                    };
                }

                matchedSpecs[method] = spec;
            }

            if (matchedSpecs.Count == 0)
            {
                continue;
            }

            var localCounter = probeCounter;
            var rewriter = new CompositeProbeRewriter(
                semanticModel,
                matchedSpecs,
                manifest,
                explicitId =>
                {
                    localCounter++;
                    return !string.IsNullOrWhiteSpace(explicitId) ? explicitId : $"p-{localCounter:D4}";
                });

            var newRoot = rewriter.Visit(root);
            probeCounter = localCounter;

            if (newRoot is null || rewriter.InsertedProbeCount == 0)
            {
                continue;
            }

            var newTree = tree.WithRootAndOptions(newRoot, tree.Options);
            treeReplacements.Add((tree, newTree, filePath, relativePath, rewriter.RewrittenMethodCount));
        }

        if (treeReplacements.Count == 0)
        {
            return (rewrittenDocs, warnings, compilationErrors);
        }

        if (verifyCompilation)
        {
            var originalErrorCount = compilation.GetDiagnostics().Count(d => d.Severity == DiagnosticSeverity.Error);
            var verifiedComp = updatedCompilation.AddReferences(runtimeMetadataRef);
            foreach (var rep in treeReplacements)
            {
                verifiedComp = verifiedComp.ReplaceSyntaxTree(rep.OldTree, rep.NewTree);
            }

            var newErrors = verifiedComp.GetDiagnostics()
                .Where(d => d.Severity == DiagnosticSeverity.Error)
                .ToList();

            if (newErrors.Count > originalErrorCount)
            {
                foreach (var err in newErrors)
                {
                    compilationErrors.Add($"[{projectName}] {err.Id}: {err.GetMessage()} ({err.Location.GetLineSpan().Path}:{err.Location.GetLineSpan().StartLinePosition.Line + 1})");
                }
            }
        }

        foreach (var rep in treeReplacements)
        {
            rewrittenDocs.Add(new RewrittenDocumentResult(
                projectName,
                projectFilePath,
                rep.FilePath,
                rep.RelativePath,
                rep.NewTree.GetText().ToString(),
                rep.MethodCount,
                compilationErrors));
        }

        return (rewrittenDocs, warnings, compilationErrors);
    }

    public static string ResolveSolutionPath(string solutionPath, string baseDirectory)
    {
        return Path.IsPathRooted(solutionPath)
            ? Path.GetFullPath(solutionPath)
            : Path.GetFullPath(Path.Combine(baseDirectory, solutionPath));
    }

    private static List<TargetSelector> FindAllMatchingSelectors(
        IReadOnlyList<TargetSelector> selectors,
        string projectName,
        string assemblyName,
        string ns,
        string fullTypeName,
        string shortTypeName,
        string methodName,
        string signature,
        string relativePath,
        string fullPath,
        int startLine,
        int endLine)
    {
        var matches = new List<TargetSelector>();
        foreach (var selector in selectors)
        {
            if (!string.IsNullOrWhiteSpace(selector.Project) &&
                !GlobMatcher.IsMatch(projectName, selector.Project))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(selector.Assembly) &&
                !GlobMatcher.IsMatch(assemblyName, selector.Assembly))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(selector.Namespace) &&
                !GlobMatcher.IsMatch(ns, selector.Namespace))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(selector.Type) &&
                !GlobMatcher.IsMatch(fullTypeName, selector.Type) &&
                !GlobMatcher.IsMatch(shortTypeName, selector.Type))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(selector.Method) &&
                !GlobMatcher.IsMatch(methodName, selector.Method))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(selector.Signature) &&
                !GlobMatcher.IsMatch(signature, selector.Signature))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(selector.File))
            {
                var fileMatches = GlobMatcher.IsAnyMatch(relativePath, [selector.File]) ||
                                  GlobMatcher.IsAnyMatch(fullPath, [selector.File]);
                if (!fileMatches)
                {
                    continue;
                }
            }

            if (selector.Lines is not null)
            {
                var overlaps = startLine <= selector.Lines.End && endLine >= selector.Lines.Start;
                if (!overlaps)
                {
                    continue;
                }
            }

            if (!string.IsNullOrWhiteSpace(selector.NodeKind) &&
                !selector.NodeKind.Equals("MethodDeclaration", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            matches.Add(selector);
        }

        return matches;
    }

    private static bool IsExcluded(
        string projectName,
        string assemblyName,
        string relativePath,
        string fullTypeName,
        IReadOnlyList<string> excludes)
    {
        if (excludes.Count == 0)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(projectName) && GlobMatcher.IsAnyMatch(projectName, excludes))
        {
            return true;
        }
        if (!string.IsNullOrEmpty(assemblyName) && GlobMatcher.IsAnyMatch(assemblyName, excludes))
        {
            return true;
        }
        if (!string.IsNullOrEmpty(relativePath) && GlobMatcher.IsAnyMatch(relativePath, excludes))
        {
            return true;
        }
        if (!string.IsNullOrEmpty(fullTypeName) && GlobMatcher.IsAnyMatch(fullTypeName, excludes))
        {
            return true;
        }

        return false;
    }

    private static bool IsGeneratedSyntaxTree(SyntaxTree tree)
    {
        var path = tree.FilePath;
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var normalized = path.Replace('\\', '/');
        return normalized.Contains("/obj/", StringComparison.OrdinalIgnoreCase) ||
               normalized.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase) ||
               normalized.EndsWith(".generated.cs", StringComparison.OrdinalIgnoreCase) ||
               normalized.EndsWith(".AssemblyInfo.cs", StringComparison.OrdinalIgnoreCase) ||
               normalized.EndsWith(".GlobalUsings.g.cs", StringComparison.OrdinalIgnoreCase);
    }

    private static string ComputeRelativePath(string rootDirectory, string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return string.Empty;
        }

        try
        {
            return Path.GetRelativePath(rootDirectory, filePath).Replace('\\', '/');
        }
        catch
        {
            return filePath.Replace('\\', '/');
        }
    }
}
