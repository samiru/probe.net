using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Probe.Build;
using Probe.Cli;
using Probe.Collector;
using Probe.Core.Collector;
using Xunit;

namespace Probe.IntegrationTests;

[Collection("ProbeCliSerial")]
public sealed class EnterprisePhase4Tests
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

    private static int GetFreeTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    [Fact]
    public async Task MultiProjectEnterpriseSolution_VisualStudioPrep_BlazorDiagnostics_And_DistributedHttpTracing()
    {
        var repoRoot = FindRepoRoot();
        var samplesDir = Path.Combine(repoRoot, "samples");
        var enterpriseSln = Path.Combine(samplesDir, "Probe.Sample.Enterprise.sln");
        var enterprisePlan = Path.Combine(samplesDir, "enterprise-plan.json");

        var blazorLaunchOrig = Path.Combine(samplesDir, "Probe.Sample.Blazor", "Properties", "launchSettings.json");
        var apiLaunchOrig = Path.Combine(samplesDir, "Probe.Sample.Api", "Properties", "launchSettings.json");
        var blazorLaunchExistedBefore = File.Exists(blazorLaunchOrig);
        var apiLaunchExistedBefore = File.Exists(apiLaunchOrig);

        var tempRoot = Path.Combine(Path.GetTempPath(), "probe-p4-ent-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        var previousHome = Environment.GetEnvironmentVariable("PROBE_HOME");
        Environment.SetEnvironmentVariable("PROBE_HOME", tempRoot);

        var pipePrefix = "probe-p4-" + Guid.NewGuid().ToString("N")[..10];
        var workspaceDir = Path.Combine(tempRoot, "ws-enterprise");

        try
        {
            // 1. Inspect multi-project Enterprise solution
            var (inspCode, inspOut, inspErr) = await RunCliAsync("inspect", enterpriseSln, "--json");
            Assert.True(inspCode == ExitCodes.Success, $"inspect failed: {inspErr}");
            using (var doc = JsonDocument.Parse(inspOut))
            {
                var names = doc.RootElement.GetProperty("projects").EnumerateArray()
                    .Select(p => p.GetProperty("name").GetString())
                    .ToHashSet(StringComparer.Ordinal);
                Assert.Contains("Probe.Sample.Api", names);
                Assert.Contains("Probe.Sample.Blazor", names);
            }

            // 2. Instrument multi-project solution + prepare Visual Studio F5 launch profiles (--vs-profile)
            var (instCode, instOut, instErr) = await RunCliAsync(
                "instrument", enterprisePlan, "--workspace", workspaceDir, "--vs-profile", "--pipe", pipePrefix, "--json");
            Assert.True(instCode == ExitCodes.Success, $"instrument failed: {instOut}\n{instErr}");

            using (var doc = JsonDocument.Parse(instOut))
            {
                Assert.True(doc.RootElement.GetProperty("succeeded").GetBoolean());
                Assert.True(doc.RootElement.GetProperty("instrumentedProbes").GetInt32() >= 18);
                var vs = doc.RootElement.GetProperty("visualStudio");
                var updatedProfiles = vs.GetProperty("updatedLaunchSettingsFiles").EnumerateArray().Select(e => e.GetString()!).ToList();
                Assert.Equal(2, updatedProfiles.Count);
                foreach (var lp in updatedProfiles)
                {
                    Assert.True(File.Exists(lp));
                    var content = File.ReadAllText(lp);
                    Assert.Contains(VisualStudioWorkflowPreparer.LaunchProfileName, content);
                    Assert.Contains(ProbePipeNaming.GetRuntimePipeName(pipePrefix), content);
                }
            }

            // Original repo launchSettings must remain untouched!
            Assert.Equal(blazorLaunchExistedBefore, File.Exists(blazorLaunchOrig));
            Assert.Equal(apiLaunchExistedBefore, File.Exists(apiLaunchOrig));

            // 3. Build isolated multi-project solution
            var (buildCode, buildOut, buildErr) = await RunCliAsync("build", "--workspace", workspaceDir, "--json");
            Assert.True(buildCode == ExitCodes.Success, $"build failed: {buildOut}\n{buildErr}");

            var state = IsolatedWorkspaceBuilder.LoadWorkspaceState(workspaceDir);
            Assert.True(state.BuiltProjectOutputs.ContainsKey("Probe.Sample.Api"));
            Assert.True(state.BuiltProjectOutputs.ContainsKey("Probe.Sample.Blazor"));

            var apiDll = state.BuiltProjectOutputs["Probe.Sample.Api"];
            var blazorDll = state.BuiltProjectOutputs["Probe.Sample.Blazor"];

            // 4. Start live collector and run TRUE cross-process HTTP distributed trace:
            //    Probe.Sample.Blazor (--run-blazor-scenario --api-url ...) -> HTTP W3C traceparent -> Probe.Sample.Api
            var store = new SessionStore(Path.Combine(tempRoot, "sessions"));
            await using var server = new ProbeCollectorServer(store, pipePrefix);
            server.LoadManifest(state.ManifestPath);
            server.Start();

            var (startCode, startOut, startErr) = await RunCliAsync(
                "collect", "start", "--session", "distributed-blazor-api", "--workspace", workspaceDir, "--pipe", pipePrefix, "--json");
            Assert.True(startCode == ExitCodes.Success, $"collect start failed: {startErr}");
            var sessionId = JsonDocument.Parse(startOut).RootElement.GetProperty("status").GetProperty("activeSessionId").GetString()!;

            var port = GetFreeTcpPort();
            var apiUrl = $"http://127.0.0.1:{port}";

            var apiPsi = new ProcessStartInfo("dotnet", $"\"{apiDll}\" --urls {apiUrl}")
            {
                WorkingDirectory = Path.GetDirectoryName(apiDll)!,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            apiPsi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
            apiPsi.Environment["PROBE_COLLECTOR_PIPE"] = server.RuntimePipeName;
            apiPsi.Environment["PROBE_MANIFEST_PATH"] = state.ManifestPath;
            apiPsi.Environment["PROBE_ENABLED"] = "1";
            apiPsi.Environment["PROBE_ACTIVITY_PROPAGATION"] = "1";

            using var apiProc = Process.Start(apiPsi)!;
            try
            {
                // Wait until API server is listening (probe /api/dashboard or TCP port)
                var ready = await WaitForTcpPortAsync(port, TimeSpan.FromSeconds(10));
                Assert.True(ready, "Expected instrumented Probe.Sample.Api web server to start listening.");

                // Run instrumented Blazor component scenario calling live API over HTTP
                var (blazorRunCode, blazorRunOut, blazorRunErr) = await RunCliAsync(
                    "run", "--workspace", workspaceDir, "--project", "Probe.Sample.Blazor",
                    "--pipe", pipePrefix, "--json", "--", "--run-blazor-scenario", "--api-url", apiUrl);
                Assert.True(blazorRunCode == ExitCodes.Success, $"Blazor run failed: {blazorRunOut}\n{blazorRunErr}");

                using (var runDoc = JsonDocument.Parse(blazorRunOut))
                {
                    var appOut = runDoc.RootElement.GetProperty("standardOutput").GetString()!;
                    Assert.Contains("\"SourceMode\":\"distributed-http\"", appOut);
                    Assert.Contains("\"LoadCount\":3", appOut);
                }

                // Wait briefly for API process events to flush over pipe to collector
                var gotBothPids = await WaitUntilAsync(() =>
                {
                    var evs = store.LoadSession(sessionId).Events;
                    return Task.FromResult(evs.Select(e => e.ProcessId).Distinct().Count() >= 2 && evs.Count >= 40);
                }, TimeSpan.FromSeconds(6));
                Assert.True(gotBothPids, "Expected telemetry from both Blazor and API processes in the same session.");

                await RunCliAsync("collect", "stop", "--pipe", pipePrefix, "--json");
            }
            finally
            {
                try
                {
                    if (!apiProc.HasExited)
                    {
                        apiProc.Kill(entireProcessTree: true);
                        apiProc.WaitForExit(3000);
                    }
                }
                catch { }
            }

            // 5. Analyze distributed session and verify BOTH Blazor diagnostics AND W3C cross-process trace correlation!
            var (analyzeCode, analyzeOut, analyzeErr) = await RunCliAsync("analyze", "--session", sessionId, "--top", "30", "--json");
            Assert.True(analyzeCode == ExitCodes.Success, $"analyze failed: {analyzeErr}");

            using var analysisDoc = JsonDocument.Parse(analyzeOut);
            var root = analysisDoc.RootElement;

            // Verify distributed W3C trace spanned BOTH Blazor and API processes!
            var distTraces = root.GetProperty("distributedTraces").EnumerateArray().ToList();
            Assert.NotEmpty(distTraces);
            Assert.Contains(distTraces, t => t.GetProperty("processIds").GetArrayLength() == 2);

            // Verify Blazor diagnostics detected the deliberate code-behind bottlenecks!
            var blazorDiag = root.GetProperty("blazorDiagnostics");
            Assert.NotEqual(JsonValueKind.Null, blazorDiag.ValueKind);
            var findings = blazorDiag.GetProperty("findings").EnumerateArray()
                .Select(f => f.GetProperty("kind").GetString())
                .ToHashSet(StringComparer.Ordinal);
            Assert.Contains("RepeatedParameterProcessing", findings);
            Assert.Contains("DuplicateLifecycleDataLoading", findings);
            Assert.Contains("ExcessiveRenderRequests", findings);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PROBE_HOME", previousHome);
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static async Task<bool> WaitForTcpPortAsync(int port, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, port);
                return true;
            }
            catch
            {
                await Task.Delay(100);
            }
        }
        return false;
    }

    private static async Task<bool> WaitUntilAsync(Func<Task<bool>> predicate, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (await predicate()) return true;
            await Task.Delay(50);
        }
        return await predicate();
    }
}
