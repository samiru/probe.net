using System.Runtime.Loader;
using System.Text.Json;
using System.Threading.Tasks.Sources;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Probe.Analysis;
using Probe.Core.Json;
using Probe.Core.Manifest;
using Probe.Core.Planning;
using Probe.Core.Telemetry;
using Probe.Roslyn;
using Probe.Runtime;
using Xunit;

namespace Probe.Roslyn.Tests;

[Collection("RoslynRuntimeSerial")]
public sealed class DifferentialRewriterTests : IDisposable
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

    private static CSharpCompilation CompileSource(string source, string filePath, string[] preprocessorSymbols)
    {
        var parseOpts = CSharpParseOptions.Default
            .WithLanguageVersion(LanguageVersion.Latest)
            .WithPreprocessorSymbols(preprocessorSymbols);

        var tree = CSharpSyntaxTree.ParseText(source, parseOpts, path: filePath);
        return CSharpCompilation.Create(
            "Diff_" + Guid.NewGuid().ToString("N"),
            [tree],
            BaseReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
    }

    private static (string Rewritten, ProbeManifest Manifest, List<string> VerifyErrors, CSharpCompilation RewrittenComp)
        RewriteAndCompile(string source, InstrumentationPlan plan, string filePath = "Fixture.cs", string[]? symbols = null)
    {
        var syms = symbols ?? ["DEBUG"];
        var origComp = CompileSource(source, filePath, syms);
        var manifest = new ProbeManifest { Session = plan.Session };
        var checksums = new Dictionary<string, SourceFileChecksum>(StringComparer.OrdinalIgnoreCase);
        var counter = 0;

        var (docs, _, errors) = RoslynInstrumentationEngine.RewriteCompilation(
            "DiffProj",
            "DiffProj",
            "DiffProj.csproj",
            origComp,
            plan,
            Environment.CurrentDirectory,
            MetadataReference.CreateFromFile(typeof(ProbeScope).Assembly.Location),
            verifyCompilation: true,
            ref counter,
            manifest,
            checksums);

        var rewritten = docs.FirstOrDefault()?.RewrittenSourceText ?? source;
        var rewrittenComp = CompileSource(rewritten, filePath, syms);
        return (rewritten, manifest, errors, rewrittenComp);
    }

    private static async Task<(T Result, List<ProbeEvent> Events)> ExecuteAssemblyAsync<T>(
        CSharpCompilation compilation,
        bool enableRuntime,
        Func<System.Reflection.Assembly, Task<T>> invokeAsync)
    {
        using var ms = new MemoryStream();
        var emit = compilation.Emit(ms);
        Assert.True(emit.Success, string.Join("\n", emit.Diagnostics));
        ms.Position = 0;

        var tempDir = Path.Combine(Path.GetTempPath(), "probe-diff-rt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var eventsPath = Path.Combine(tempDir, "events.jsonl");

        var alc = new AssemblyLoadContext("DiffAlc_" + Guid.NewGuid().ToString("N"), isCollectible: true);
        try
        {
            ProbeRuntime.Configure(new ProbeRuntimeOptions
            {
                SessionId = "diff-session",
                OutputPath = eventsPath,
                Enabled = enableRuntime
            });

            var asm = alc.LoadFromStream(ms);
            var result = await invokeAsync(asm);
            ProbeRuntime.FlushAndShutdown();

            var events = File.Exists(eventsPath)
                ? File.ReadAllLines(eventsPath)
                    .Where(l => !string.IsNullOrWhiteSpace(l))
                    .Select(l => JsonSerializer.Deserialize<ProbeEvent>(l, ProbeJson.Compact)!)
                    .ToList()
                : [];

            return (result, events);
        }
        finally
        {
            alc.Unload();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task EscapedKeywordIdentifier_AwaitLocalSplit_PreservesAtPrefixAndExecutesProbe()
    {
        const string source = """
            using System.Threading.Tasks;

            public static class Fixture
            {
                public static async Task<int> RunAsync()
                {
                    var @event = await Task.FromResult(42);
                    return @event;
                }
            }
            """;

        var plan = new InstrumentationPlan
        {
            Session = "escaped-event",
            Solution = "Fixture.sln",
            Targets =
            [
                new TargetSelector
                {
                    Type = "Fixture",
                    Method = "RunAsync",
                    Probes = [ProbeKindNames.Await]
                }
            ]
        };

        var origComp = CompileSource(source, "Fixture.cs", ["DEBUG"]);
        var (rewritten, manifest, verifyErrors, rewComp) = RewriteAndCompile(source, plan);

        Assert.Empty(verifyErrors);
        Assert.Empty(rewComp.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        Assert.Contains("@event", rewritten);
        var awaitProbe = Assert.Single(manifest.Probes, p => p.ProbeKind == ProbeKindNames.Await);

        var (origVal, _) = await ExecuteAssemblyAsync(origComp, enableRuntime: false, async asm =>
            await (Task<int>)asm.GetType("Fixture")!.GetMethod("RunAsync")!.Invoke(null, null)!);
        var (disabledVal, disabledEvents) = await ExecuteAssemblyAsync(rewComp, enableRuntime: false, async asm =>
            await (Task<int>)asm.GetType("Fixture")!.GetMethod("RunAsync")!.Invoke(null, null)!);
        var (enabledVal, enabledEvents) = await ExecuteAssemblyAsync(rewComp, enableRuntime: true, async asm =>
            await (Task<int>)asm.GetType("Fixture")!.GetMethod("RunAsync")!.Invoke(null, null)!);

        Assert.Equal(42, origVal);
        Assert.Equal(42, disabledVal);
        Assert.Equal(42, enabledVal);
        Assert.Empty(disabledEvents);
        var ev = Assert.Single(enabledEvents);
        Assert.Equal(awaitProbe.ProbeId, ev.ProbeId);
        Assert.Equal("await", ev.EventType);
    }

    [Fact]
    public async Task DifferentialMatrix_OriginalVsDisabledVsEnabled_PreservesSemanticsSideEffectsAndDisposal()
    {
        const string source = """
            #nullable enable
            using System;
            using System.Collections.Generic;
            using System.Threading;
            using System.Threading.Tasks;
            using System.Threading.Tasks.Sources;

            namespace DiffSample;

            public sealed class SingleUseValueTaskSource : IValueTaskSource<int>
            {
                private ManualResetValueTaskSourceCore<int> _core;
                private int _consumed;

                public SingleUseValueTaskSource(int value)
                {
                    _core.SetResult(value);
                }

                public int GetResult(short token)
                {
                    if (Interlocked.Increment(ref _consumed) > 1)
                        throw new InvalidOperationException("ValueTask consumed more than once!");
                    return _core.GetResult(token);
                }

                public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);
                public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
                    => _core.OnCompleted(continuation, state, token, flags);

                public ValueTask<int> AsValueTask() => new(this, _core.Version);
            }

            public sealed class TrackedDisposable : IDisposable, IAsyncDisposable
            {
                private readonly List<string> _log;
                private readonly string _tag;
                public TrackedDisposable(List<string> log, string tag) { _log = log; _tag = tag; _log.Add("open:" + tag); }
                public void Dispose() => _log.Add("dispose:" + _tag);
                public ValueTask DisposeAsync() { _log.Add("adispose:" + _tag); return ValueTask.CompletedTask; }
            }

            public sealed class Subject
            {
                public int SideEffectEvalCount { get; private set; }

                private int NextStep(List<string> log, int value)
                {
                    SideEffectEvalCount++;
                    log.Add("eval:" + value);
                    return value * 2;
                }

                public async Task<string> RunFullMatrixAsync(List<string> log, int @class, string? maybeNull, CancellationToken ct)
                {
                    // Local name collisions with generated probe variable prefixes
                    int __probe_scope = 1;
                    int __probe_scope_1 = 2;

                    // Sync completion await + escaped keyword local
                    var @event = await Task.FromResult(@class + __probe_scope + __probe_scope_1);
                    log.Add("after-sync-await:" + @event);

                    // Real async suspension + ConfigureAwait(false)
                    await Task.Delay(10).ConfigureAwait(false);
                    log.Add("after-delay");

                    // Single-consumption IValueTaskSource ValueTask
                    var vtSource = new SingleUseValueTaskSource(21);
                    var vtVal = await vtSource.AsValueTask().ConfigureAwait(false);
                    log.Add("after-vt:" + vtVal);

                    // Synchronous invocation with side-effect evaluation count
                    var computed = NextStep(log, vtVal);

                    // using + await using disposal order
                    using (var syncRes = new TrackedDisposable(log, "sync"))
                    {
                        log.Add("inside-using");
                    }
                    await using var asyncRes = new TrackedDisposable(log, "async");
                    log.Add("after-await-using-decl");

                    // Nullable local + conditional compilation
                    string? tag;
            #if DEBUG
                    tag = maybeNull?.ToUpperInvariant() ?? "NONE";
            #else
                    tag = "RELEASE";
            #endif
                    log.Add("tag:" + tag);

                    // Early return branch
                    if (@class < 0)
                    {
                        return "early";
                    }

                    // Exception & cancellation checks
                    try { await ThrowAsync(log); } catch (InvalidOperationException) { log.Add("caught-ioe"); }
                    using var cancelCts = new CancellationTokenSource();
                    cancelCts.Cancel();
                    try { await CancelAsync(cancelCts.Token); } catch (OperationCanceledException) { log.Add("caught-oce"); }

                    return $"{@event}:{computed}:{tag}:{SideEffectEvalCount}";
                }

                public async Task ThrowAsync(List<string> log)
                {
                    await Task.Yield();
                    log.Add("about-to-throw");
                    throw new InvalidOperationException("expected-failure");
                }

                public async Task CancelAsync(CancellationToken ct)
                {
                    await Task.Delay(200, ct);
                }
            }
            """;

        var plan = new InstrumentationPlan
        {
            Session = "diff-matrix",
            Solution = "Diff.sln",
            Targets =
            [
                new TargetSelector
                {
                    Type = "DiffSample.Subject",
                    Probes = [ProbeKindNames.Method, ProbeKindNames.Await, ProbeKindNames.Invocation, ProbeKindNames.Value]
                }
            ]
        };

        var syms = new[] { "DEBUG" };
        var origComp = CompileSource(source, "Subject.cs", syms);
        var (_, manifest, verifyErrors, rewComp) = RewriteAndCompile(source, plan, "Subject.cs", syms);

        Assert.Empty(verifyErrors);
        Assert.Empty(rewComp.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        // 4 methods on DiffSample.Subject: NextStep, RunFullMatrixAsync, ThrowAsync, CancelAsync
        Assert.Equal(4, manifest.Probes.Count(p => p.ProbeKind == ProbeKindNames.Method));
        Assert.True(manifest.Probes.Count(p => p.ProbeKind == ProbeKindNames.Await) >= 4);

        async Task<(string ReturnVal, List<string> Log)> InvokeAsync(System.Reflection.Assembly asm)
        {
            var log = new List<string>();
            dynamic subj = Activator.CreateInstance(asm.GetType("DiffSample.Subject")!)!;
            var ret = await (Task<string>)subj.RunFullMatrixAsync(log, 10, "ok", CancellationToken.None);
            return (ret, log);
        }

        var (origRes, _) = await ExecuteAssemblyAsync(origComp, enableRuntime: false, InvokeAsync);
        var (disabledRes, disabledEvents) = await ExecuteAssemblyAsync(rewComp, enableRuntime: false, InvokeAsync);
        var (enabledRes, enabledEvents) = await ExecuteAssemblyAsync(rewComp, enableRuntime: true, InvokeAsync);

        // Identical return values and exact identical side-effect & disposal order across all 3 modes!
        Assert.Equal(origRes.ReturnVal, disabledRes.ReturnVal);
        Assert.Equal(origRes.ReturnVal, enabledRes.ReturnVal);
        Assert.Equal(origRes.Log, disabledRes.Log);
        Assert.Equal(origRes.Log, enabledRes.Log);

        // Disabled mode recorded ZERO events; enabled mode recorded real method, await, invocation, and value probes!
        Assert.Empty(disabledEvents);
        Assert.Contains(enabledEvents, e => e.EventType == "method" && e.Outcome == ProbeEventOutcome.Faulted && e.ExceptionType == "System.InvalidOperationException");
        Assert.Contains(enabledEvents, e => e.EventType == "method" && e.Outcome == ProbeEventOutcome.Canceled);
        Assert.True(enabledEvents.Count(e => e.EventType == "await") >= 4);
        Assert.Contains(enabledEvents, e => e.EventType == "value" && e.ObservedValueKind == "numeric" && e.ObservedValue == 10);
    }

    [Fact]
    public async Task ParallelSiblings_BarrierVerifiedParentage_And_DeterministicExclusiveIntervalUnion()
    {
        // 1. Barrier-synchronized parallel siblings under Task.WhenAll
        const string source = """
            using System.Threading;
            using System.Threading.Tasks;

            namespace BarrierSample;

            public sealed class ParallelWorker
            {
                private readonly CountdownEvent _entered = new(2);

                public async Task<int> ParentAsync()
                {
                    var t1 = SiblingAsync(1);
                    var t2 = SiblingAsync(2);
                    var res = await Task.WhenAll(t1, t2).ConfigureAwait(false);
                    return res[0] + res[1];
                }

                public async Task<int> SiblingAsync(int id)
                {
                    await Task.Yield();
                    _entered.Signal();
                    _entered.Wait(2000);
                    await Task.Delay(15).ConfigureAwait(false);
                    return id * 10;
                }
            }
            """;

        var plan = new InstrumentationPlan
        {
            Session = "barrier-whenall",
            Solution = "Barrier.sln",
            Targets = [new TargetSelector { Type = "BarrierSample.ParallelWorker", Probes = [ProbeKindNames.Method] }]
        };

        var (_, manifest, errors, rewComp) = RewriteAndCompile(source, plan, "ParallelWorker.cs");
        Assert.Empty(errors);

        var (sum, events) = await ExecuteAssemblyAsync(rewComp, enableRuntime: true, async asm =>
        {
            dynamic worker = Activator.CreateInstance(asm.GetType("BarrierSample.ParallelWorker")!)!;
            return await (Task<int>)worker.ParentAsync();
        });

        Assert.Equal(30, sum);
        var parentProbeId = manifest.Probes.Single(p => p.Method == "ParentAsync").ProbeId;
        var siblingProbeId = manifest.Probes.Single(p => p.Method == "SiblingAsync").ProbeId;

        var parentEv = Assert.Single(events, e => e.ProbeId == parentProbeId);
        var siblingEvs = events.Where(e => e.ProbeId == siblingProbeId).ToList();
        Assert.Equal(2, siblingEvs.Count);
        Assert.All(siblingEvs, s => Assert.Equal(parentEv.InvocationId, s.ParentInvocationId));
        Assert.NotEqual(siblingEvs[0].InvocationId, siblingEvs[1].InvocationId);

        // 2. Deterministic synthetic interval arithmetic: parent [0,100], children [10,70] and [40,90] -> 20 ms exclusive!
        const long freq = 1_000_000;
        var baseUtc = DateTime.UtcNow.Ticks;
        var synthEvents = new List<ProbeEvent>
        {
            new() { ProcessId = 1, InvocationId = 1, ProbeId = parentProbeId, StartUtcTicks = baseUtc, StartTimestamp = 0, EndTimestamp = 100_000, TimestampFrequency = freq, DurationMs = 100 },
            new() { ProcessId = 1, InvocationId = 2, ParentInvocationId = 1, ProbeId = siblingProbeId, StartUtcTicks = baseUtc + 10_000, StartTimestamp = 10_000, EndTimestamp = 70_000, TimestampFrequency = freq, DurationMs = 60 },
            new() { ProcessId = 1, InvocationId = 3, ParentInvocationId = 1, ProbeId = siblingProbeId, StartUtcTicks = baseUtc + 40_000, StartTimestamp = 40_000, EndTimestamp = 90_000, TimestampFrequency = freq, DurationMs = 50 }
        };

        var report = new SessionAnalyzer().Analyze(manifest, synthEvents, []);
        var parentStats = Assert.Single(report.Symbols, s => s.ProbeId == parentProbeId);
        Assert.Equal(100.0, parentStats.TotalElapsedMs);
        Assert.Equal(20.0, parentStats.TotalExclusiveMs); // union([10,70],[40,90]) = [10,90] = 80 -> 100 - 80 = 20 ms!
        Assert.Equal(30.0, parentStats.TotalParallelOverlapMs); // (60+50) - 80 = 30 ms overlap
        Assert.Contains("not CPU time", report.MeasurementNote, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RepeatedInstrumentation_SkipsAlreadyInstrumentedAndDoesNotDoubleCount()
    {
        const string source = """
            namespace DupSample;
            public static class Counter
            {
                public static int Inc(int x) => x + 1;
            }
            """;

        var plan = new InstrumentationPlan
        {
            Session = "dup-check",
            Solution = "Dup.sln",
            Targets = [new TargetSelector { Type = "DupSample.Counter", Probes = [ProbeKindNames.Method] }]
        };

        var (pass1Source, manifest1, errors1, pass1Comp) = RewriteAndCompile(source, plan, "Counter.cs");
        Assert.Empty(errors1);
        Assert.Single(manifest1.Probes);

        var (pass2Source, manifest2, errors2, pass2Comp) = RewriteAndCompile(pass1Source, plan, "Counter.cs");
        Assert.Empty(errors2);
        Assert.Empty(manifest2.Probes);
        Assert.Contains(manifest2.Skipped, s => s.ReasonCode == "AlreadyInstrumented");

        var (val1, ev1) = await ExecuteAssemblyAsync(pass1Comp, enableRuntime: true, asm =>
            Task.FromResult((int)asm.GetType("DupSample.Counter")!.GetMethod("Inc")!.Invoke(null, [5])!));
        var (val2, ev2) = await ExecuteAssemblyAsync(pass2Comp, enableRuntime: true, asm =>
            Task.FromResult((int)asm.GetType("DupSample.Counter")!.GetMethod("Inc")!.Invoke(null, [5])!));

        Assert.Equal(6, val1);
        Assert.Equal(6, val2);
        Assert.Single(ev1);
        Assert.Single(ev2); // Never double-counted!
    }
}
