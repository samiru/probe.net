using System.Runtime.Loader;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Probe.Core.Json;
using Probe.Core.Manifest;
using Probe.Core.Planning;
using Probe.Core.Telemetry;
using Probe.Roslyn;
using Probe.Runtime;
using Xunit;

namespace Probe.Roslyn.Tests;

[CollectionDefinition("RoslynRuntimeSerial", DisableParallelization = true)]
public sealed class RoslynRuntimeSerialCollection;

[Collection("RoslynRuntimeSerial")]
public sealed class FineGrainedRewriterTests : IDisposable
{
    private static readonly MetadataReference[] BaseReferences = CreateBaseReferences();

    public void Dispose()
    {
        ProbeRuntime.FlushAndShutdown();
    }

    private static MetadataReference[] CreateBaseReferences()
    {
        var trusted = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))?
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries) ?? [];

        var refs = new List<MetadataReference>();
        foreach (var path in trusted)
        {
            var name = Path.GetFileNameWithoutExtension(path);
            if (name is "System.Runtime" or "System.Private.CoreLib" or "System.Console" or "System.Linq"
                or "System.Collections" or "System.Threading" or "System.Threading.Tasks" or "netstandard")
            {
                refs.Add(MetadataReference.CreateFromFile(path));
            }
        }

        refs.Add(MetadataReference.CreateFromFile(typeof(ProbeScope).Assembly.Location));
        return refs.ToArray();
    }

    private static (string Rewritten, ProbeManifest Manifest, List<string> Errors, CSharpCompilation Compiled)
        RewriteAndCompile(string source, InstrumentationPlan plan, string filePath = "Subject.cs")
    {
        var parseOpts = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest);
        var tree = CSharpSyntaxTree.ParseText(source, parseOpts, path: filePath);
        var comp = CSharpCompilation.Create(
            "FgTest_" + Guid.NewGuid().ToString("N"),
            [tree],
            BaseReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        var manifest = new ProbeManifest { Session = plan.Session };
        var checksums = new Dictionary<string, SourceFileChecksum>(StringComparer.OrdinalIgnoreCase);
        var counter = 0;

        var (docs, _, errors) = RoslynInstrumentationEngine.RewriteCompilation(
            "TestProj",
            "TestProj",
            "TestProj.csproj",
            comp,
            plan,
            Environment.CurrentDirectory,
            MetadataReference.CreateFromFile(typeof(ProbeScope).Assembly.Location),
            verifyCompilation: true,
            ref counter,
            manifest,
            checksums);

        var rewritten = docs.FirstOrDefault()?.RewrittenSourceText ?? source;
        var rewrittenTree = CSharpSyntaxTree.ParseText(rewritten, parseOpts, path: filePath);
        var rewrittenComp = CSharpCompilation.Create(
            "FgRewritten_" + Guid.NewGuid().ToString("N"),
            [rewrittenTree],
            BaseReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        return (rewritten, manifest, errors, rewrittenComp);
    }

    private static List<ProbeEvent> ExecuteWithTelemetry(CSharpCompilation compilation, Func<AssemblyLoadContext, System.Reflection.Assembly, Task> invokeAsync)
    {
        using var ms = new MemoryStream();
        var emit = compilation.Emit(ms);
        Assert.True(emit.Success, string.Join("\n", emit.Diagnostics));
        ms.Position = 0;

        var tempDir = Path.Combine(Path.GetTempPath(), "probe-fg-rt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var eventsPath = Path.Combine(tempDir, "events.jsonl");

        var alc = new AssemblyLoadContext("FgAlc_" + Guid.NewGuid().ToString("N"), isCollectible: true);
        try
        {
            ProbeRuntime.Configure(new ProbeRuntimeOptions
            {
                SessionId = "fg-test",
                OutputPath = eventsPath,
                Enabled = true
            });

            var asm = alc.LoadFromStream(ms);
            invokeAsync(alc, asm).GetAwaiter().GetResult();
            ProbeRuntime.FlushAndShutdown();

            return File.Exists(eventsPath)
                ? File.ReadAllLines(eventsPath)
                    .Where(l => !string.IsNullOrWhiteSpace(l))
                    .Select(l => JsonSerializer.Deserialize<ProbeEvent>(l, ProbeJson.Compact)!)
                    .ToList()
                : [];
        }
        finally
        {
            alc.Unload();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void AwaitProbe_PreservesConfigureAwaitValueTaskSingleConsumptionAndSkipsComplexAwait()
    {
        const string source = """
            #nullable enable
            using System;
            using System.Threading;
            using System.Threading.Tasks;

            namespace Sample;

            public sealed class AsyncWorker
            {
                public int ValueTaskCreations { get; private set; }

                private async ValueTask<int> SingleUseValueTaskAsync(int x)
                {
                    ValueTaskCreations++;
                    await Task.Delay(5).ConfigureAwait(false);
                    return x * 10;
                }

                private async Task<bool> CheckFlagAsync()
                {
                    await Task.Yield();
                    return true;
                }

                public async Task<int> RunAsync(int input)
                {
                    await Task.Delay(5).ConfigureAwait(false);
                    var first = await SingleUseValueTaskAsync(input).ConfigureAwait(false);
                    int second = 0;
                    second = await SingleUseValueTaskAsync(input + 1);
                    if (await CheckFlagAsync())
                    {
                        return first + second;
                    }
                    return 0;
                }
            }
            """;

        var plan = new InstrumentationPlan
        {
            Session = "await-test",
            Solution = "Test.sln",
            Targets =
            [
                new TargetSelector
                {
                    Type = "Sample.AsyncWorker",
                    Method = "RunAsync",
                    Probes = [ProbeKindNames.Method, ProbeKindNames.Await]
                }
            ]
        };

        var (_, manifest, errors, comp) = RewriteAndCompile(source, plan);

        Assert.Empty(errors);
        Assert.Empty(comp.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));

        // 1 method probe + 3 safe await probes (Delay, var first = await, second = await)
        Assert.Equal(1, manifest.Probes.Count(p => p.ProbeKind == ProbeKindNames.Method));
        Assert.Equal(3, manifest.Probes.Count(p => p.ProbeKind == ProbeKindNames.Await));
        // Complex `if (await CheckFlagAsync())` explicitly skipped!
        Assert.Contains(manifest.Skipped, s => s.ReasonCode == "ComplexAwaitContext");

        int? actualResult = null;
        int? creations = null;
        var events = ExecuteWithTelemetry(comp, async (_, asm) =>
        {
            dynamic worker = Activator.CreateInstance(asm.GetType("Sample.AsyncWorker")!)!;
            actualResult = await (Task<int>)worker.RunAsync(3);
            creations = (int)worker.ValueTaskCreations;
        });

        Assert.Equal(70, actualResult); // 3*10 + 4*10
        Assert.Equal(2, creations);     // ValueTask created & awaited exact twice (no double consumption)
        Assert.Equal(4, events.Count);  // 1 method + 3 await events
        Assert.Equal(3, events.Count(e => e.EventType == "await"));
    }

    [Fact]
    public void LoopProbe_AggregatesAllLoopKindsIntoSingleEventPerLoop()
    {
        const string source = """
            using System.Collections.Generic;

            namespace Sample;

            public sealed class LoopRunner
            {
                public int RunAllLoops()
                {
                    int total = 0;

                    for (int i = 0; i < 10; i++)
                    {
                        if (i == 5) continue;
                        total += i;
                    }

                    foreach (var item in new[] { 1, 2, 3, 4 })
                    {
                        total += item;
                    }

                    int w = 0;
                    while (w < 6)
                    {
                        w++;
                        if (w == 4) break;
                        total += w;
                    }

                    int d = 0;
                    do
                    {
                        d++;
                        total += d;
                    } while (d < 3);

                    return total;
                }
            }
            """;

        var plan = new InstrumentationPlan
        {
            Session = "loop-test",
            Solution = "Test.sln",
            Targets =
            [
                new TargetSelector
                {
                    Type = "Sample.LoopRunner",
                    Method = "RunAllLoops",
                    Probes = [ProbeKindNames.Method, ProbeKindNames.Loop]
                }
            ]
        };

        var (_, manifest, errors, comp) = RewriteAndCompile(source, plan);

        Assert.Empty(errors);
        Assert.Empty(comp.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        Assert.Equal(4, manifest.Probes.Count(p => p.ProbeKind == ProbeKindNames.Loop));

        int result = 0;
        var events = ExecuteWithTelemetry(comp, (_, asm) =>
        {
            dynamic runner = Activator.CreateInstance(asm.GetType("Sample.LoopRunner")!)!;
            result = (int)runner.RunAllLoops();
            return Task.CompletedTask;
        });

        // Expected: for(0+1+2+3+4+6+7+8+9=40) + foreach(10) + while(1+2+3=6) + do(1+2+3=6) = 62
        Assert.Equal(62, result);

        var loopEvents = events.Where(e => e.EventType == "loop").ToList();
        // Exactly 4 aggregated loop events (NOT 10+4+4+3 = 21 events!)
        Assert.Equal(4, loopEvents.Count);
        var counts = loopEvents.Select(e => e.IterationCount).OrderBy(c => c).ToList();
        Assert.Equal([3L, 4L, 4L, 10L], counts);
    }

    [Fact]
    public void BranchProbe_RecordsExactHitCountsForIfElseAndSwitch()
    {
        const string source = """
            namespace Sample;

            public sealed class Classifier
            {
                public string Classify(int value)
                {
                    string tag;
                    if (value < 0)
                    {
                        tag = "neg";
                    }
                    else if (value == 0)
                    {
                        tag = "zero";
                    }
                    else
                    {
                        tag = "pos";
                    }

                    switch (tag)
                    {
                        case "neg":
                            return "N";
                        case "zero":
                            return "Z";
                        default:
                            return "P";
                    }
                }
            }
            """;

        var plan = new InstrumentationPlan
        {
            Session = "branch-test",
            Solution = "Test.sln",
            Targets =
            [
                new TargetSelector
                {
                    Type = "Sample.Classifier",
                    Method = "Classify",
                    Probes = [ProbeKindNames.Method, ProbeKindNames.Branch]
                }
            ]
        };

        var (_, manifest, errors, comp) = RewriteAndCompile(source, plan);

        Assert.Empty(errors);
        Assert.Empty(comp.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        Assert.Equal(6, manifest.Probes.Count(p => p.ProbeKind == ProbeKindNames.Branch));

        var outputs = new List<string>();
        var events = ExecuteWithTelemetry(comp, (_, asm) =>
        {
            dynamic cls = Activator.CreateInstance(asm.GetType("Sample.Classifier")!)!;
            outputs.Add((string)cls.Classify(-5));
            outputs.Add((string)cls.Classify(10));
            outputs.Add((string)cls.Classify(20));
            return Task.CompletedTask;
        });

        Assert.Equal(["N", "P", "P"], outputs);
        var branchEvents = events.Where(e => e.EventType == "branch").ToList();
        Assert.Equal(6, branchEvents.Count); // 2 branch hits per call x 3 calls
    }

    [Fact]
    public void InvocationProbe_InstrumentsSafeCallsAndSkipsOutVarDeclarations()
    {
        const string source = """
            using System;

            namespace Sample;

            public sealed class Invoker
            {
                private int Double(int x) => x * 2;

                public int Execute(string raw)
                {
                    var parsedOk = int.TryParse(raw, out var number);
                    if (!parsedOk) return -1;
                    var doubled = Double(number);
                    return Double(doubled);
                }
            }
            """;

        var plan = new InstrumentationPlan
        {
            Session = "inv-test",
            Solution = "Test.sln",
            Targets =
            [
                new TargetSelector
                {
                    Type = "Sample.Invoker",
                    Method = "Execute",
                    Probes = [ProbeKindNames.Method, ProbeKindNames.Invocation]
                }
            ]
        };

        var (_, manifest, errors, comp) = RewriteAndCompile(source, plan);

        Assert.Empty(errors);
        Assert.Empty(comp.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        Assert.Contains(manifest.Skipped, s => s.ReasonCode == "DeclaresOutOrPatternVariable");
        Assert.Equal(2, manifest.Probes.Count(p => p.ProbeKind == ProbeKindNames.Invocation));

        int result = 0;
        var events = ExecuteWithTelemetry(comp, (_, asm) =>
        {
            dynamic inv = Activator.CreateInstance(asm.GetType("Sample.Invoker")!)!;
            result = (int)inv.Execute("7");
            return Task.CompletedTask;
        });

        Assert.Equal(28, result);
        Assert.Equal(2, events.Count(e => e.EventType == "invocation"));
    }

    [Fact]
    public void BlockProbe_ValidatesVariableScopeSafetyAndSkipsEscapingLocals()
    {
        const string source = """
            namespace Sample;

            public sealed class BlockSubject
            {
                public int SafeSlice()
                {
                    int acc = 0;
                    acc += 10;
                    acc += 20;
                    return acc;
                }

                public int UnsafeEscapingSlice()
                {
                    int declared = 5;
                    declared += 1;
                    return declared;
                }
            }
            """;

        // SafeSlice: lines 8-9 are `acc += 10; acc += 20;` (no new locals escaping)
        // UnsafeEscapingSlice: lines 15-16 declare `declared` which is returned on line 17 -> MUST be skipped!
        var plan = new InstrumentationPlan
        {
            Session = "block-test",
            Solution = "Test.sln",
            Targets =
            [
                new TargetSelector
                {
                    Type = "Sample.BlockSubject",
                    Method = "SafeSlice",
                    Lines = new LineRange { Start = 8, End = 9 },
                    Probes = [ProbeKindNames.Method, ProbeKindNames.Block]
                },
                new TargetSelector
                {
                    Type = "Sample.BlockSubject",
                    Method = "UnsafeEscapingSlice",
                    Lines = new LineRange { Start = 15, End = 16 },
                    Probes = [ProbeKindNames.Method, ProbeKindNames.Block]
                }
            ]
        };

        var (_, manifest, errors, comp) = RewriteAndCompile(source, plan);

        Assert.Empty(errors);
        Assert.Empty(comp.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));

        // SafeSlice got 1 block probe; UnsafeEscapingSlice's block probe was skipped!
        var blockProbe = Assert.Single(manifest.Probes, p => p.ProbeKind == ProbeKindNames.Block);
        Assert.Equal("SafeSlice", blockProbe.Method);
        Assert.Contains(manifest.Skipped, s => s.ReasonCode == "BlockVariableEscapesScope");

        int safeRes = 0, unsafeRes = 0;
        var events = ExecuteWithTelemetry(comp, (_, asm) =>
        {
            dynamic subj = Activator.CreateInstance(asm.GetType("Sample.BlockSubject")!)!;
            safeRes = (int)subj.SafeSlice();
            unsafeRes = (int)subj.UnsafeEscapingSlice();
            return Task.CompletedTask;
        });

        Assert.Equal(30, safeRes);
        Assert.Equal(6, unsafeRes);
        Assert.Single(events, e => e.EventType == "block");
    }

    [Fact]
    public void StatementAndCounterProbes_CompileAndEmitEvents()
    {
        const string source = """
            namespace Sample;

            public sealed class CounterSubject
            {
                public int Compute(int x)
                {
                    var y = x + 1;
                    return y * 2;
                }
            }
            """;

        var plan = new InstrumentationPlan
        {
            Session = "stmt-counter-test",
            Solution = "Test.sln",
            Targets =
            [
                new TargetSelector
                {
                    Type = "Sample.CounterSubject",
                    Method = "Compute",
                    Probes = [ProbeKindNames.Counter, ProbeKindNames.Statement]
                }
            ]
        };

        var (_, manifest, errors, comp) = RewriteAndCompile(source, plan);

        Assert.Empty(errors);
        Assert.Empty(comp.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        Assert.Single(manifest.Probes, p => p.ProbeKind == ProbeKindNames.Counter);
        Assert.Equal(2, manifest.Probes.Count(p => p.ProbeKind == ProbeKindNames.Statement));

        int res = 0;
        var events = ExecuteWithTelemetry(comp, (_, asm) =>
        {
            dynamic subj = Activator.CreateInstance(asm.GetType("Sample.CounterSubject")!)!;
            res = (int)subj.Compute(10);
            return Task.CompletedTask;
        });

        Assert.Equal(22, res);
        Assert.Single(events, e => e.EventType == "counter");
        Assert.Equal(2, events.Count(e => e.EventType == "statement"));
    }

    [Fact]
    public void ValueProbe_CapturesSafeMetadataOnlyAndNeverEnumeratesIEnumerable()
    {
        const string source = """
            #nullable enable
            using System.Collections.Generic;

            namespace Sample;

            public sealed class ValueSubject
            {
                public int Process(int count, bool flag, string? text, List<int> list, IEnumerable<int> lazy)
                {
                    return count + (flag ? 1 : 0) + (text?.Length ?? 0) + list.Count;
                }
            }
            """;

        var plan = new InstrumentationPlan
        {
            Session = "value-test",
            Solution = "Test.sln",
            Targets =
            [
                new TargetSelector
                {
                    Type = "Sample.ValueSubject",
                    Method = "Process",
                    Probes = [ProbeKindNames.Method, ProbeKindNames.Value]
                }
            ]
        };

        var (_, manifest, errors, comp) = RewriteAndCompile(source, plan);

        Assert.Empty(errors);
        Assert.Empty(comp.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        Assert.Equal(5, manifest.Probes.Count(p => p.ProbeKind == ProbeKindNames.Value));

        var enumerated = false;
        IEnumerable<int> GuardedLazy()
        {
            enumerated = true;
            yield return 1;
        }

        int res = 0;
        var events = ExecuteWithTelemetry(comp, (_, asm) =>
        {
            dynamic subj = Activator.CreateInstance(asm.GetType("Sample.ValueSubject")!)!;
            res = (int)subj.Process(7, true, "hello", new List<int> { 1, 2, 3 }, GuardedLazy());
            return Task.CompletedTask;
        });

        Assert.Equal(16, res);
        Assert.False(enumerated, "Value probe MUST NEVER enumerate IEnumerable<T>!");

        var valEvents = events.Where(e => e.EventType == "value").ToList();
        Assert.Equal(5, valEvents.Count);
        Assert.Contains(valEvents, e => e.ObservedValueKind == "numeric" && e.ObservedValue == 7);
        Assert.Contains(valEvents, e => e.ObservedValueKind == "boolean" && e.ObservedValue == 1);
        Assert.Contains(valEvents, e => e.ObservedValueKind == "string_length" && e.ObservedValue == 5);
        Assert.Contains(valEvents, e => e.ObservedValueKind == "collection_count" && e.ObservedValue == 3);
        Assert.Contains(valEvents, e => e.ObservedValueKind == "null_check" && e.ObservedValue == 1);
    }
}
