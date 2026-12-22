using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Probe.Core.Manifest;
using Probe.Core.Planning;
using Probe.Roslyn;
using Probe.Runtime;
using Xunit;

namespace Probe.Roslyn.Tests;

public sealed class MethodProbeRewriterTests
{
    private static readonly MetadataReference[] BaseReferences = CreateBaseReferences();

    private static MetadataReference[] CreateBaseReferences()
    {
        var trustedAssemblies = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))?
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries) ?? [];

        var refs = new List<MetadataReference>();
        foreach (var path in trustedAssemblies)
        {
            var name = Path.GetFileNameWithoutExtension(path);
            if (name is "System.Runtime" or "System.Private.CoreLib" or "System.Console" or "System.Linq"
                or "System.Collections" or "System.Threading" or "System.Threading.Tasks" or "netstandard"
                or "System.Diagnostics.Process" or "System.Runtime.CompilerServices.Unsafe")
            {
                refs.Add(MetadataReference.CreateFromFile(path));
            }
        }

        refs.Add(MetadataReference.CreateFromFile(typeof(ProbeScope).Assembly.Location));
        return refs.ToArray();
    }

    private static CSharpCompilation CreateCompilation(string source, string filePath = "TestSubject.cs", string[]? preprocessorSymbols = null)
    {
        var parseOptions = CSharpParseOptions.Default
            .WithLanguageVersion(LanguageVersion.Latest)
            .WithPreprocessorSymbols(preprocessorSymbols ?? ["DEBUG"]);

        var tree = CSharpSyntaxTree.ParseText(source, parseOptions, path: filePath);
        return CSharpCompilation.Create(
            "TestSubject_" + Guid.NewGuid().ToString("N"),
            [tree],
            BaseReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true, nullableContextOptions: NullableContextOptions.Enable));
    }

    private static (string RewrittenSource, ProbeManifest Manifest, List<string> Errors, CSharpCompilation RewrittenCompilation)
        RewriteSource(string source, InstrumentationPlan plan, string filePath = "TestSubject.cs")
    {
        var compilation = CreateCompilation(source, filePath);
        var manifest = new ProbeManifest { Session = plan.Session };
        var checksums = new Dictionary<string, SourceFileChecksum>(StringComparer.OrdinalIgnoreCase);
        var counter = 0;

        var (docs, _, errors) = RoslynInstrumentationEngine.RewriteCompilation(
            "TestProject",
            "TestProject",
            "TestProject.csproj",
            compilation,
            plan,
            Path.GetDirectoryName(Path.GetFullPath(filePath)) ?? Environment.CurrentDirectory,
            MetadataReference.CreateFromFile(typeof(ProbeScope).Assembly.Location),
            verifyCompilation: true,
            ref counter,
            manifest,
            checksums);

        var rewrittenSource = docs.FirstOrDefault()?.RewrittenSourceText ?? source;
        var rewrittenComp = CreateCompilation(rewrittenSource, filePath);
        return (rewrittenSource, manifest, errors, rewrittenComp);
    }

    [Fact]
    public async Task Rewrite_AllSupportedConstructs_CompilesCleanlyAndMatchesBehavior()
    {
        const string source = """
            #nullable enable
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using System.Threading;
            using System.Threading.Tasks;

            namespace Sample;

            public sealed class DisposableResource : IDisposable
            {
                public bool Disposed { get; private set; }
                public void Dispose() => Disposed = true;
            }

            public class Calculator
            {
                public void EmptyMethod() { }

                public int SyncAdd(int a, int b)
                {
                    if (a < 0) return -1;
                    return a + b;
                }

                public int ExpressionBodiedValue(int x) => x * 2;

                public void ExpressionBodiedVoid(List<int> log) => log.Add(42);

                public T GenericIdentity<T>(T value) where T : notnull => value;

                public int Overload(int x) => x + 1;
                public int Overload(string s) => s.Length;

                public int NestedLoopsAndUsing(int n)
                {
                    using var res = new DisposableResource();
                    int sum = 0;
                    for (int i = 0; i < n; i++)
                    {
                        for (int j = 0; j < n; j++)
                        {
                            sum += i + j;
                        }
                    }
                    return sum;
                }

                public int RecursiveFact(int n)
                {
                    if (n <= 1) return 1;
                    return n * RecursiveFact(n - 1);
                }

                public async Task AsyncVoidLikeTask()
                {
                    await Task.Delay(5).ConfigureAwait(false);
                }

                public async Task<int> AsyncSumWhenAllAsync(int a, int b)
                {
                    var t1 = AsyncDoubleAsync(a);
                    var t2 = AsyncDoubleAsync(b);
                    var results = await Task.WhenAll(t1, t2).ConfigureAwait(false);
                    return results.Sum();
                }

                public async Task<int> AsyncDoubleAsync(int x)
                {
                    await Task.Delay(5).ConfigureAwait(false);
                    return x * 2;
                }

                public async ValueTask<int> AsyncValueTaskAsync(int x)
                {
                    await Task.Yield();
                    return x + 10;
                }

                public async ValueTask AsyncNonGenericValueTaskAsync() => await Task.Delay(2);

                public string? NullableAndConditional(string? input)
                {
            #if DEBUG
                    return input?.ToUpperInvariant();
            #else
                    return input;
            #endif
                }

                public int ThrowsError()
                {
                    throw new InvalidOperationException("boom");
                }

                public async Task CancelableAsync(CancellationToken ct)
                {
                    await Task.Delay(500, ct);
                }
            }
            """;

        var plan = new InstrumentationPlan
        {
            Session = "rewriter-full",
            Solution = "Test.sln",
            Targets = [new TargetSelector { Type = "Sample.Calculator", Probes = [ProbeKindNames.Method] }]
        };

        var (rewritten, manifest, errors, rewrittenComp) = RewriteSource(source, plan);

        Assert.Empty(errors);
        Assert.Empty(rewrittenComp.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        Assert.Equal(17, manifest.Probes.Count);
        Assert.Empty(manifest.Skipped);

        // Compile and run BOTH original and rewritten assemblies and verify identical observable behavior
        var origComp = CreateCompilation(source);
        using var origMs = new MemoryStream();
        using var rewMs = new MemoryStream();
        Assert.True(origComp.Emit(origMs).Success);
        Assert.True(rewrittenComp.Emit(rewMs).Success);
        origMs.Position = 0;
        rewMs.Position = 0;

        var alc = new AssemblyLoadContext("CompareAlc", isCollectible: true);
        try
        {
            var origAsm = alc.LoadFromStream(origMs);
            var rewAsm = alc.LoadFromStream(rewMs);

            dynamic origCalc = Activator.CreateInstance(origAsm.GetType("Sample.Calculator")!)!;
            dynamic rewCalc = Activator.CreateInstance(rewAsm.GetType("Sample.Calculator")!)!;

            Assert.Equal((int)origCalc.SyncAdd(3, 4), (int)rewCalc.SyncAdd(3, 4));
            Assert.Equal((int)origCalc.SyncAdd(-2, 4), (int)rewCalc.SyncAdd(-2, 4));
            Assert.Equal((int)origCalc.ExpressionBodiedValue(7), (int)rewCalc.ExpressionBodiedValue(7));
            Assert.Equal((int)origCalc.Overload(5), (int)rewCalc.Overload(5));
            Assert.Equal((int)origCalc.Overload("hello"), (int)rewCalc.Overload("hello"));
            Assert.Equal((int)origCalc.NestedLoopsAndUsing(4), (int)rewCalc.NestedLoopsAndUsing(4));
            Assert.Equal((int)origCalc.RecursiveFact(5), (int)rewCalc.RecursiveFact(5));
            Assert.Equal((string?)origCalc.NullableAndConditional("abc"), (string?)rewCalc.NullableAndConditional("abc"));
            Assert.Equal((string?)origCalc.NullableAndConditional(null), (string?)rewCalc.NullableAndConditional(null));

            var origSum = await (Task<int>)origCalc.AsyncSumWhenAllAsync(3, 4);
            var rewSum = await (Task<int>)rewCalc.AsyncSumWhenAllAsync(3, 4);
            Assert.Equal(origSum, rewSum);

            var origVt = await ((ValueTask<int>)origCalc.AsyncValueTaskAsync(5)).AsTask();
            var rewVt = await ((ValueTask<int>)rewCalc.AsyncValueTaskAsync(5)).AsTask();
            Assert.Equal(origVt, rewVt);

            Assert.Throws<InvalidOperationException>(() => { _ = (int)rewCalc.ThrowsError(); });

            using var cts = new CancellationTokenSource();
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await (Task)rewCalc.CancelableAsync(cts.Token));
        }
        finally
        {
            alc.Unload();
        }
    }

    [Fact]
    public void Rewrite_UnsupportedConstructs_AreExplicitlySkippedAndReported()
    {
        const string source = """
            using System;
            using System.Collections.Generic;
            using System.Runtime.CompilerServices;
            using System.Threading.Tasks;

            namespace Sample;

            public ref struct MyRefStruct
            {
                public int Value;
                public int GetValue() => Value;
            }

            public abstract class UnsupportedExamples
            {
                public abstract void AbstractMethod();

                public IEnumerable<int> IteratorMethod()
                {
                    yield return 1;
                    yield return 2;
                }

                public async IAsyncEnumerable<int> AsyncIteratorMethod()
                {
                    await Task.Yield();
                    yield return 1;
                }

                private int _field = 5;
                public ref int RefReturnMethod() => ref _field;

                public unsafe int UnsafeMethod(int* ptr) => *ptr;

                public async void AsyncVoidMethod()
                {
                    await Task.Yield();
                }

                public int GotoMethod(int x)
                {
                    if (x > 0) goto done;
                    return 0;
                done:
                    return x;
                }

                [CompilerGenerated]
                public int CompilerGeneratedMethod() => 1;

                public Task<int> NonAsyncTaskPassThrough() => Task.FromResult(42);

                public ValueTask<int> NonAsyncValueTaskPassThrough() => ValueTask.FromResult(42);

                public int SpanParamMethod(ReadOnlySpan<char> span) => span.Length;
            }
            """;

        var plan = new InstrumentationPlan
        {
            Session = "unsupported-test",
            Solution = "Test.sln",
            Targets = [new TargetSelector { Namespace = "Sample", Probes = [ProbeKindNames.Method] }]
        };

        var (_, manifest, errors, _) = RewriteSource(source, plan);

        Assert.Empty(errors);
        Assert.Empty(manifest.Probes);

        var codes = manifest.Skipped.Select(s => s.ReasonCode).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("NoBody", codes);
        Assert.Contains("Iterator", codes);
        Assert.Contains("AsyncIterator", codes);
        Assert.Contains("RefReturn", codes);
        Assert.Contains("UnsafeCode", codes);
        Assert.Contains("AsyncVoid", codes);
        Assert.Contains("GotoControlFlow", codes);
        Assert.Contains("CompilerGenerated", codes);
        Assert.Contains("NonAsyncTaskPassThrough", codes);
        Assert.Contains("NonAsyncValueTaskPassThrough", codes);
        Assert.Contains("RefStruct", codes);
    }

    [Fact]
    public void Rewrite_DuplicateInstrumentation_IsPrevented()
    {
        const string source = """
            namespace Sample;
            public class Service
            {
                public int Work(int x) => x + 1;
            }
            """;

        var plan = new InstrumentationPlan
        {
            Session = "dup-test",
            Solution = "Test.sln",
            Targets = [new TargetSelector { Type = "Sample.Service", Probes = [ProbeKindNames.Method] }]
        };

        var (firstPass, manifest1, errors1, _) = RewriteSource(source, plan);
        Assert.Empty(errors1);
        Assert.Single(manifest1.Probes);

        // Run a second pass on the already-instrumented source
        var (_, manifest2, errors2, _) = RewriteSource(firstPass, plan);
        Assert.Empty(errors2);
        Assert.Empty(manifest2.Probes);
        var skipped = Assert.Single(manifest2.Skipped);
        Assert.Equal("AlreadyInstrumented", skipped.ReasonCode);
    }

    [Fact]
    public void Rewrite_OverloadedMethods_ResolvedBySignature()
    {
        const string source = """
            namespace Sample;
            public class Api
            {
                public int Process(int id) => id;
                public int Process(string name) => name.Length;
            }
            """;

        var plan = new InstrumentationPlan
        {
            Session = "overload-test",
            Solution = "Test.sln",
            Targets =
            [
                new TargetSelector
                {
                    Signature = "Sample.Api.Process(string)",
                    Probes = [ProbeKindNames.Method]
                }
            ]
        };

        var (_, manifest, errors, _) = RewriteSource(source, plan);
        Assert.Empty(errors);
        var probe = Assert.Single(manifest.Probes);
        Assert.Equal("Sample.Api.Process(string)", probe.Signature);
    }

    [Fact]
    public async Task Phase0_MsBuildWorkspace_LoadsRealProjectSuccessfully()
    {
        var repoRoot = FindRepoRoot();
        var coreProj = Path.Combine(repoRoot, "src", "Probe.Core", "Probe.Core.csproj");
        Assert.True(File.Exists(coreProj), $"Expected project at {coreProj}");

        var engine = new RoslynInstrumentationEngine();
        var inspection = await engine.InspectAsync(coreProj);

        var project = Assert.Single(inspection.Projects);
        Assert.Equal("Probe.Core", project.Name);
        Assert.NotEmpty(project.Types);
        Assert.Contains(project.Types, t => t.Name == "PlanValidator");
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Probe.sln")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not locate Probe.sln from test base directory.");
    }
}
