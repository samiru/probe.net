using System.Diagnostics;
using System.Text.Json;
using Probe.Cli;
using Probe.Collector;
using Probe.Core.Collector;
using Probe.Core.Json;
using Probe.Core.Manifest;
using Probe.Runtime;
using Xunit;

namespace Probe.IntegrationTests;

[Collection("ProbeCliSerial")]
public sealed class CollectorIpcIntegrationTests
{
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
        throw new InvalidOperationException("Could not locate Probe.sln.");
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunCliAsync(params string[] args)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var app = new ProbeCliApp(stdout, stderr);
        var exitCode = await app.RunAsync(args);
        return (exitCode, stdout.ToString(), stderr.ToString());
    }

    [Fact]
    public async Task CollectorUnavailable_RuntimeFailsSafelyWithoutThrowing()
    {
        var missingPipe = "probe-missing-" + Guid.NewGuid().ToString("N");
        var ex = Record.Exception(() =>
        {
            ProbeRuntime.Configure(new ProbeRuntimeOptions
            {
                SessionId = "disconnected-test",
                CollectorPipeName = missingPipe,
                Enabled = true
            });

            using (ProbeScope.Enter("p-0001")) { }
            ProbeRuntime.FlushAndShutdown();
        });

        Assert.Null(ex);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task LiveCollector_DynamicProbeControl_PauseResumeClearMark_WorksWithoutProcessRestart()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "probe-ipc-live-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        var sessionsRoot = Path.Combine(tempRoot, "sessions");
        var previousHome = Environment.GetEnvironmentVariable("PROBE_HOME");
        Environment.SetEnvironmentVariable("PROBE_HOME", tempRoot);

        var pipePrefix = "probe-test-" + Guid.NewGuid().ToString("N")[..10];
        var manifestPath = Path.Combine(tempRoot, "manifest.json");
        var manifest = new ProbeManifest
        {
            Session = "live-ipc",
            Probes =
            [
                new ProbeMetadata
                {
                    ProbeId = "p-0001", Project = "App", Namespace = "App.Services",
                    Type = "App.Services.OrderService", Method = "LoadAsync",
                    SymbolDisplay = "OrderService.LoadAsync", Signature = "App.Services.OrderService.LoadAsync()",
                    RelativeFilePath = "OrderService.cs", StartLine = 10
                },
                new ProbeMetadata
                {
                    ProbeId = "p-0002", Project = "App", Namespace = "App.Services",
                    Type = "App.Services.PricingService", Method = "GetDiscountAsync",
                    SymbolDisplay = "PricingService.GetDiscountAsync", Signature = "App.Services.PricingService.GetDiscountAsync()",
                    RelativeFilePath = "PricingService.cs", StartLine = 20
                }
            ]
        };
        await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(manifest, ProbeJson.Pretty));

        var store = new SessionStore(sessionsRoot);
        await using var server = new ProbeCollectorServer(store, pipePrefix);
        server.LoadManifest(manifestPath);
        server.Start();

        try
        {
            // 1. Start recording session via CLI control pipe
            var (startCode, startOut, startErr) = await RunCliAsync(
                "collect", "start", "--session", "live-ipc", "--manifest", manifestPath, "--pipe", pipePrefix, "--json");
            Assert.True(startCode == ExitCodes.Success, $"collect start failed: {startErr}");
            string sessionId;
            using (var doc = JsonDocument.Parse(startOut))
            {
                Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
                sessionId = doc.RootElement.GetProperty("status").GetProperty("activeSessionId").GetString()!;
            }

            // 2. Connect live runtime over user-scoped named pipe
            ProbeRuntime.Configure(new ProbeRuntimeOptions
            {
                SessionId = sessionId,
                CollectorPipeName = server.RuntimePipeName,
                ManifestPath = manifestPath,
                Enabled = true
            });

            // Wait until runtime connects and server sees the process
            var connected = await WaitUntilAsync(async () =>
            {
                var (c, o, _) = await RunCliAsync("collect", "processes", "--pipe", pipePrefix, "--json");
                if (c != 0) return false;
                using var d = JsonDocument.Parse(o);
                return d.RootElement.GetProperty("processes").GetArrayLength() >= 1 &&
                       d.RootElement.GetProperty("processes")[0].GetProperty("isConnected").GetBoolean();
            }, TimeSpan.FromSeconds(5));
            Assert.True(connected, "Expected runtime process to connect to collector over named pipe.");

            // 3. Emit both probes while enabled
            using (ProbeScope.Enter("p-0001")) { Thread.Sleep(5); }
            using (ProbeScope.Enter("p-0002")) { Thread.Sleep(5); }

            Assert.True(await WaitUntilAsync(() => Task.FromResult(store.LoadSession(sessionId).Events.Count >= 2), TimeSpan.FromSeconds(4)),
                "Expected 2 initial events to stream to collector.");

            // 4. Disable p-0002 LIVE by method wildcard (without restarting runtime!)
            var (disCode, disOut, disErr) = await RunCliAsync(
                "probes", "disable", "--method", "*Discount*", "--pipe", pipePrefix, "--json");
            Assert.True(disCode == ExitCodes.Success, $"probes disable failed: {disErr}");
            using (var doc = JsonDocument.Parse(disOut))
            {
                Assert.Equal(1, doc.RootElement.GetProperty("notifiedProcesses").GetInt32());
                Assert.Contains("p-0002", doc.RootElement.GetProperty("affectedProbeIds").EnumerateArray().Select(e => e.GetString()));
            }

            // Verify probes list reports p-0001 ON and p-0002 OFF
            var (listCode, listOut, _) = await RunCliAsync("probes", "list", "--pipe", pipePrefix, "--json");
            Assert.Equal(ExitCodes.Success, listCode);
            using (var doc = JsonDocument.Parse(listOut))
            {
                var probes = doc.RootElement.GetProperty("probes").EnumerateArray().ToList();
                Assert.True(probes.Single(p => p.GetProperty("probeId").GetString() == "p-0001").GetProperty("enabled").GetBoolean());
                Assert.False(probes.Single(p => p.GetProperty("probeId").GetString() == "p-0002").GetProperty("enabled").GetBoolean());
            }

            // Clear session, then invoke both probes — ONLY p-0001 should record!
            var (clrCode, _, clrErr) = await RunCliAsync("collect", "clear", "--pipe", pipePrefix, "--json");
            Assert.True(clrCode == ExitCodes.Success, $"collect clear failed: {clrErr}");

            // Record scenario marker
            var (markCode, _, markErr) = await RunCliAsync("collect", "mark", "--name", "AfterDisable", "--phase", "start", "--pipe", pipePrefix, "--json");
            Assert.True(markCode == ExitCodes.Success, $"collect mark failed: {markErr}");

            using (ProbeScope.Enter("p-0001")) { Thread.Sleep(5); }
            using (ProbeScope.Enter("p-0002")) { Thread.Sleep(5); }

            Assert.True(await WaitUntilAsync(() => Task.FromResult(store.LoadSession(sessionId).Events.Count == 1), TimeSpan.FromSeconds(4)));
            await Task.Delay(150);
            var afterDisableEvents = store.LoadSession(sessionId).Events;
            Assert.Single(afterDisableEvents);
            Assert.Equal("p-0001", afterDisableEvents[0].ProbeId);

            // 5. Pause recording LIVE -> neither probe should record
            var (pauseCode, _, _) = await RunCliAsync("collect", "pause", "--pipe", pipePrefix, "--json");
            Assert.Equal(ExitCodes.Success, pauseCode);

            using (ProbeScope.Enter("p-0001")) { Thread.Sleep(3); }
            await Task.Delay(150);
            Assert.Single(store.LoadSession(sessionId).Events);

            // 6. Resume + reset probe overrides LIVE -> both probes record again!
            var (resCode, _, _) = await RunCliAsync("collect", "resume", "--pipe", pipePrefix, "--json");
            Assert.Equal(ExitCodes.Success, resCode);
            var (rstCode, _, _) = await RunCliAsync("probes", "reset", "--pipe", pipePrefix, "--json");
            Assert.Equal(ExitCodes.Success, rstCode);

            using (ProbeScope.Enter("p-0001")) { Thread.Sleep(4); }
            using (ProbeScope.Enter("p-0002")) { Thread.Sleep(4); }

            Assert.True(await WaitUntilAsync(() => Task.FromResult(store.LoadSession(sessionId).Events.Count >= 3), TimeSpan.FromSeconds(4)));

            var (stopCode, _, _) = await RunCliAsync("collect", "stop", "--pipe", pipePrefix, "--json");
            Assert.Equal(ExitCodes.Success, stopCode);

            // 7. Verify timeline includes both scenario marker and streamed spans
            var (tlCode, tlOut, tlErr) = await RunCliAsync("timeline", "--session", sessionId, "--json");
            Assert.True(tlCode == ExitCodes.Success, $"timeline failed: {tlErr}");
            using (var doc = JsonDocument.Parse(tlOut))
            {
                var entries = doc.RootElement.GetProperty("entries").EnumerateArray().ToList();
                Assert.Contains(entries, e => e.GetProperty("kind").GetString() == "marker" && e.GetProperty("markerName").GetString() == "AfterDisable");
                Assert.Contains(entries, e => e.GetProperty("kind").GetString() == "span" && e.GetProperty("probeId").GetString() == "p-0002");
            }
        }
        finally
        {
            ProbeRuntime.FlushAndShutdown();
            Environment.SetEnvironmentVariable("PROBE_HOME", previousHome);
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task MultiProcessCollector_CollectsFromTwoInstrumentedProcessesAndComparesSessions()
    {
        var repoRoot = FindRepoRoot();
        var planPath = Path.Combine(repoRoot, "samples", "Probe.Sample.Api", "sample-plan.json");

        var tempRoot = Path.Combine(Path.GetTempPath(), "probe-multiproc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        var previousHome = Environment.GetEnvironmentVariable("PROBE_HOME");
        Environment.SetEnvironmentVariable("PROBE_HOME", tempRoot);

        var pipePrefix = "probe-mp-" + Guid.NewGuid().ToString("N")[..10];
        var workspaceDir = Path.Combine(tempRoot, "ws");

        try
        {
            // Instrument & build sample app into isolated workspace
            var (instCode, _, instErr) = await RunCliAsync("instrument", planPath, "--workspace", workspaceDir, "--json");
            Assert.True(instCode == ExitCodes.Success, $"instrument failed: {instErr}");
            var (buildCode, buildOut, buildErr) = await RunCliAsync("build", "--workspace", workspaceDir, "--json");
            Assert.True(buildCode == ExitCodes.Success, $"build failed: {buildOut}\n{buildErr}");

            var manifestPath = Path.Combine(workspaceDir, "probe-manifest.json");
            var store = new SessionStore(Path.Combine(tempRoot, "sessions"));
            await using var server = new ProbeCollectorServer(store, pipePrefix);
            server.LoadManifest(manifestPath);
            server.Start();

            // Session 1 (Baseline): all probes enabled, run TWO concurrent instrumented OS processes!
            var (s1Code, s1Out, _) = await RunCliAsync("collect", "start", "--session", "mp-baseline", "--workspace", workspaceDir, "--pipe", pipePrefix, "--json");
            Assert.Equal(ExitCodes.Success, s1Code);
            var session1Id = JsonDocument.Parse(s1Out).RootElement.GetProperty("status").GetProperty("activeSessionId").GetString()!;

            var run1 = RunCliAsync("run", "--workspace", workspaceDir, "--pipe", pipePrefix, "--json", "--", "--run-scenario");
            var run2 = RunCliAsync("run", "--workspace", workspaceDir, "--pipe", pipePrefix, "--json", "--", "--run-scenario");
            var results = await Task.WhenAll(run1, run2);
            Assert.Equal(ExitCodes.Success, results[0].ExitCode);
            Assert.Equal(ExitCodes.Success, results[1].ExitCode);

            // Wait briefly for final flushed events over pipe, then stop session 1
            await WaitUntilAsync(() => Task.FromResult(store.LoadSession(session1Id).Events.Count >= 28), TimeSpan.FromSeconds(5));
            await RunCliAsync("collect", "stop", "--pipe", pipePrefix, "--json");

            var s1Data = store.LoadSession(session1Id);
            var distinctPids = s1Data.Events.Select(e => e.ProcessId).Distinct().ToList();
            Assert.Equal(2, distinctPids.Count);
            Assert.Equal(28, s1Data.Events.Count); // 14 events x 2 processes

            // Session 2 (Current): single process with GetCustomerDiscountAsync disabled -> compare!
            await RunCliAsync("probes", "disable", "--method", "*GetCustomerDiscountAsync*", "--pipe", pipePrefix, "--json");
            var (s2Code, s2Out, _) = await RunCliAsync("collect", "start", "--session", "mp-filtered", "--workspace", workspaceDir, "--pipe", pipePrefix, "--json");
            Assert.Equal(ExitCodes.Success, s2Code);
            var session2Id = JsonDocument.Parse(s2Out).RootElement.GetProperty("status").GetProperty("activeSessionId").GetString()!;

            var (r3Code, _, _) = await RunCliAsync("run", "--workspace", workspaceDir, "--pipe", pipePrefix, "--json", "--", "--run-scenario");
            Assert.Equal(ExitCodes.Success, r3Code);
            await WaitUntilAsync(() => Task.FromResult(store.LoadSession(session2Id).Events.Count >= 10), TimeSpan.FromSeconds(5));
            await RunCliAsync("collect", "stop", "--pipe", pipePrefix, "--json");

            var s2Data = store.LoadSession(session2Id);
            Assert.Equal(10, s2Data.Events.Count); // 14 - 4 disabled GetCustomerDiscountAsync calls

            // Compare session 1 vs session 2 via CLI
            var (cmpCode, cmpOut, cmpErr) = await RunCliAsync("compare", "--baseline", session1Id, "--current", session2Id, "--json");
            Assert.True(cmpCode == ExitCodes.Success, $"compare failed: {cmpErr}");
            using (var doc = JsonDocument.Parse(cmpOut))
            {
                var symbols = doc.RootElement.GetProperty("symbols").EnumerateArray().ToList();
                var discount = Assert.Single(symbols, s => s.GetProperty("symbol").GetString() == "PricingService.GetCustomerDiscountAsync");
                Assert.Equal("removed", discount.GetProperty("classification").GetString());
                Assert.Equal(8, discount.GetProperty("baselineCalls").GetInt32());
                Assert.Equal(0, discount.GetProperty("currentCalls").GetInt32());
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("PROBE_HOME", previousHome);
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static async Task<bool> WaitUntilAsync(Func<Task<bool>> predicate, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (await predicate())
            {
                return true;
            }
            await Task.Delay(40);
        }
        return await predicate();
    }
}
