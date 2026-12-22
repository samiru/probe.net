using System.Diagnostics;
using System.Text.Json;
using Probe.Cli;
using Probe.Core.Json;
using Probe.Core.Manifest;
using Probe.Core.Planning;
using Xunit;

namespace Probe.IntegrationTests;

[Collection("ProbeCliSerial")]
public sealed class Phase6BlazorVerificationTests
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

    private static async Task<JsonDocument> CallMcpToolAsync(string toolName, object arguments)
    {
        var request = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "tools/call",
            @params = new { name = toolName, arguments }
        });

        using var input = new StringReader(request);
        using var output = new StringWriter();
        using var stderr = new StringWriter();
        var server = new ProbeMcpServer(input, output, stderr);
        await server.RunAsync();

        var line = output.ToString().Trim();
        Assert.False(string.IsNullOrEmpty(line), $"MCP tool '{toolName}' produced empty output. stderr={stderr}");
        using var rpcDoc = JsonDocument.Parse(line);
        var result = rpcDoc.RootElement.GetProperty("result");
        var isError = result.GetProperty("isError").GetBoolean();
        var text = result.GetProperty("content")[0].GetProperty("text").GetString()!;
        Assert.False(isError, $"MCP tool '{toolName}' returned error: {text}\nstderr={stderr}");
        return JsonDocument.Parse(text);
    }

    [Fact]
    public async Task P2_McpLedBlazorInvestigation_CoarseToFineDrillDown_IndependentTimer_And_UncommittedChangesIntact()
    {
        var repoRoot = FindRepoRoot();
        var srcSamplesDir = Path.Combine(repoRoot, "samples");

        var tempRoot = Path.Combine(Path.GetTempPath(), "probe-p6-blazor-inv-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        var disposableSamples = Path.Combine(tempRoot, "repo-copy");
        var probeHome = Path.Combine(tempRoot, "probe-home");
        Directory.CreateDirectory(probeHome);

        // Copy synthetic Blazor sample + repo Directory.Build.props into a disposable directory
        Directory.CreateDirectory(disposableSamples);
        File.Copy(Path.Combine(repoRoot, "Directory.Build.props"), Path.Combine(disposableSamples, "Directory.Build.props"), overwrite: true);
        CopyDirectoryExcludingBuildOutputs(Path.Combine(srcSamplesDir, "Probe.Sample.Blazor"), Path.Combine(disposableSamples, "Probe.Sample.Blazor"));

        var clientCsPath = Path.Combine(disposableSamples, "Probe.Sample.Blazor", "Services", "EventHistoryClient.cs");
        var pageCsPath = Path.Combine(disposableSamples, "Probe.Sample.Blazor", "Components", "Pages", "EventHistory.razor.cs");
        var blazorCsproj = Path.Combine(disposableSamples, "Probe.Sample.Blazor", "Probe.Sample.Blazor.csproj");

        // Record expected hidden cause separately: 120ms unexplained delay in EventHistoryClient.FetchDashboardPayloadAsync
        var originalClient = await File.ReadAllTextAsync(clientCsPath);
        var modifiedClient = originalClient.Replace(
            "await Task.Delay(30).ConfigureAwait(false);",
            "// UNCOMMITTED-DEVELOPER-EDIT\r\n        await Task.Delay(120).ConfigureAwait(false);");
        await File.WriteAllTextAsync(clientCsPath, modifiedClient);

        // Also add an uncommitted developer comment in EventHistory.razor.cs
        var originalPage = await File.ReadAllTextAsync(pageCsPath);
        await File.WriteAllTextAsync(pageCsPath, "// UNCOMMITTED-PAGE-EDIT\r\n" + originalPage);

        // Snapshot exact SHA-256 checksums of ALL source files (including uncommitted edits) before touching anything
        var checksumsBefore = Directory.EnumerateFiles(disposableSamples, "*.cs", SearchOption.AllDirectories)
            .ToDictionary(f => f, ChecksumUtility.ComputeFileSha256);

        var previousHome = Environment.GetEnvironmentVariable("PROBE_HOME");
        Environment.SetEnvironmentVariable("PROBE_HOME", probeHome);

        try
        {
            var wsDir = Path.Combine(probeHome, "workspaces", "p6-blazor-inv");
            var pipePrefix = "probe-p6-" + Guid.NewGuid().ToString("N")[..8];

            // --- ITERATION 1: Coarse method-only plan + Visual Studio F5 profile prep via MCP ---
            var coarsePlan = new InstrumentationPlan
            {
                Version = 1,
                Session = "p6-blazor-inv",
                Solution = blazorCsproj,
                Targets =
                [
                    new TargetSelector
                    {
                        Project = "Probe.Sample.Blazor",
                        Namespace = "Probe.Sample.Blazor.*",
                        Probes = [ProbeKindNames.Method]
                    }
                ]
            };
            var coarsePlanPath = Path.Combine(tempRoot, "plan-coarse.json");
            await File.WriteAllTextAsync(coarsePlanPath, JsonSerializer.Serialize(coarsePlan, ProbeJson.Pretty));

            using (var instDoc = await CallMcpToolAsync("probe_instrument", new { planPath = coarsePlanPath, workspace = wsDir, vsProfile = true, pipe = pipePrefix }))
            {
                Assert.True(instDoc.RootElement.GetProperty("succeeded").GetBoolean());
                // Verify #line directive in isolated EventHistoryClient.cs maps back to original source file (breakpoint mapping)
                var isolatedClientCs = Path.Combine(wsDir, "src", "Services", "EventHistoryClient.cs");
                var isolatedText = await File.ReadAllTextAsync(isolatedClientCs);
                Assert.Contains("#line ", isolatedText);
                Assert.Contains("EventHistoryClient.cs", isolatedText);
                Assert.Contains("#line hidden", isolatedText);
            }

            using (var buildDoc = await CallMcpToolAsync("probe_build", new { workspace = wsDir }))
            {
                Assert.True(buildDoc.RootElement.GetProperty("succeeded").GetBoolean());
            }

            // Execute instrumented Blazor scenario with an INDEPENDENT external Stopwatch timer!
            var independentSw = Stopwatch.StartNew();
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var cli = new ProbeCliApp(stdout, stderr);
            var runExit = await cli.RunAsync(["run", "--workspace", wsDir, "--scenario", "Blazor coarse pass", "--json", "--", "--run-blazor-scenario"]);
            independentSw.Stop();
            Assert.Equal(ExitCodes.Success, runExit);

            string coarseSessionId;
            using (var runDoc = JsonDocument.Parse(stdout.ToString()))
            {
                coarseSessionId = runDoc.RootElement.GetProperty("sessionId").GetString()!;
            }

            // Query analysis via MCP to find the method with largest unexplainedElapsedMs
            string topUnexplainedType;
            string topUnexplainedMethod;
            double coarseUnexplainedMs;
            using (var analyzeDoc = await CallMcpToolAsync("probe_analyze", new { session = coarseSessionId, top = 15 }))
            {
                var root = analyzeDoc.RootElement;
                var sessionDurationMs = root.GetProperty("durationMs").GetDouble();
                // Independent timer must be >= server session duration (includes process launch) and reasonably aligned
                Assert.True(independentSw.Elapsed.TotalMilliseconds >= sessionDurationMs * 0.9,
                    $"Independent timer ({independentSw.Elapsed.TotalMilliseconds:F1}ms) should bound session duration ({sessionDurationMs:F1}ms).");

                var hotspots = root.GetProperty("hotspots").EnumerateArray().ToList();
                var topUnexplained = hotspots
                    .OrderByDescending(h => h.GetProperty("unexplainedElapsedMs").GetDouble())
                    .First();

                coarseUnexplainedMs = topUnexplained.GetProperty("unexplainedElapsedMs").GetDouble();
                var sig = topUnexplained.GetProperty("signature").GetString()!;
                Assert.Contains("FetchDashboardPayloadAsync", sig);
                Assert.True(coarseUnexplainedMs >= 300, $"Expected >= 300ms (3x 120ms) unexplained in FetchDashboardPayloadAsync, got {coarseUnexplainedMs:F1}ms");

                topUnexplainedType = "Probe.Sample.Blazor.Services.EventHistoryClient";
                topUnexplainedMethod = "FetchDashboardPayloadAsync";
            }

            // --- ITERATION 2: Drill down with fine-grained `await` probe on the identified hotspot via MCP ---
            var drillPlan = new InstrumentationPlan
            {
                Version = 1,
                Session = "p6-blazor-inv",
                Solution = blazorCsproj,
                Targets =
                [
                    new TargetSelector
                    {
                        Project = "Probe.Sample.Blazor",
                        Namespace = "Probe.Sample.Blazor.*",
                        Probes = [ProbeKindNames.Method]
                    },
                    new TargetSelector
                    {
                        Project = "Probe.Sample.Blazor",
                        Type = topUnexplainedType,
                        Method = topUnexplainedMethod,
                        Probes = [ProbeKindNames.Await]
                    }
                ]
            };
            var drillPlanPath = Path.Combine(tempRoot, "plan-drill.json");
            await File.WriteAllTextAsync(drillPlanPath, JsonSerializer.Serialize(drillPlan, ProbeJson.Pretty));

            using (var inst2 = await CallMcpToolAsync("probe_instrument", new { planPath = drillPlanPath, workspace = wsDir }))
            {
                Assert.True(inst2.RootElement.GetProperty("succeeded").GetBoolean());
            }
            using (var build2 = await CallMcpToolAsync("probe_build", new { workspace = wsDir }))
            {
                Assert.True(build2.RootElement.GetProperty("succeeded").GetBoolean());
            }

            using var stdout2 = new StringWriter();
            using var stderr2 = new StringWriter();
            var cli2 = new ProbeCliApp(stdout2, stderr2);
            Assert.Equal(ExitCodes.Success, await cli2.RunAsync(["run", "--workspace", wsDir, "--scenario", "Blazor drill-down", "--json", "--", "--run-blazor-scenario"]));
            var drillSessionId = JsonDocument.Parse(stdout2.ToString()).RootElement.GetProperty("sessionId").GetString()!;

            // Verify via MCP that the exact Task.Delay(120) await statement is identified and unexplained time dropped!
            using (var analyze2 = await CallMcpToolAsync("probe_analyze", new { session = drillSessionId, top = 20 }))
            {
                var hotspots = analyze2.RootElement.GetProperty("hotspots").EnumerateArray().ToList();
                var delayAwait = Assert.Single(hotspots, h =>
                    h.GetProperty("probeKind").GetString() == "await" &&
                    h.GetProperty("symbol").GetString()!.Contains("FetchDashboardPayloadAsync") &&
                    h.GetProperty("symbol").GetString()!.Contains("Delay"));

                Assert.Equal(3, delayAwait.GetProperty("calls").GetInt32());
                Assert.True(delayAwait.GetProperty("durationMs").GetDouble() >= 300);
                Assert.Contains("EventHistoryClient.cs", delayAwait.GetProperty("file").GetString()!);

                var fetchMethod = Assert.Single(hotspots, h =>
                    h.GetProperty("probeKind").GetString() == "method" &&
                    h.GetProperty("symbol").GetString() == "EventHistoryClient.FetchDashboardPayloadAsync");
                Assert.True(fetchMethod.GetProperty("unexplainedElapsedMs").GetDouble() < 40,
                    $"Expected FetchDashboardPayloadAsync unexplained time to drop from {coarseUnexplainedMs:F1}ms to < 40ms, got {fetchMethod.GetProperty("unexplainedElapsedMs").GetDouble():F1}ms");
            }

            // 5. Verify EVERY original source file and uncommitted edit is byte-for-byte intact!
            foreach (var (file, expectedSha) in checksumsBefore)
            {
                Assert.Equal(expectedSha, ChecksumUtility.ComputeFileSha256(file));
            }
            Assert.Contains("UNCOMMITTED-DEVELOPER-EDIT", await File.ReadAllTextAsync(clientCsPath));
            Assert.Contains("UNCOMMITTED-PAGE-EDIT", await File.ReadAllTextAsync(pageCsPath));
        }
        finally
        {
            Environment.SetEnvironmentVariable("PROBE_HOME", previousHome);
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static void CopyDirectoryExcludingBuildOutputs(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.EnumerateFiles(sourceDir))
        {
            File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), overwrite: true);
        }
        foreach (var dir in Directory.EnumerateDirectories(sourceDir))
        {
            var name = Path.GetFileName(dir);
            if (name is "bin" or "obj" or ".git" or ".vs") continue;
            CopyDirectoryExcludingBuildOutputs(dir, Path.Combine(destDir, name));
        }
    }
}
