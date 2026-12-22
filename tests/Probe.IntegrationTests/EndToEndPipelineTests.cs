using System.Diagnostics;
using System.Text.Json;
using Probe.Cli;
using Probe.Core.Manifest;
using Xunit;

namespace Probe.IntegrationTests;

[CollectionDefinition("ProbeCliSerial", DisableParallelization = true)]
public sealed class ProbeCliSerialCollection;

[Collection("ProbeCliSerial")]
public sealed class EndToEndPipelineTests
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
    public async Task EndToEnd_CliPipeline_InstrumentsBuildsRunsAndDetectsSampleBottlenecks()
    {
        var repoRoot = FindRepoRoot();
        var sampleDir = Path.Combine(repoRoot, "samples", "Probe.Sample.Api");
        var sampleCsproj = Path.Combine(sampleDir, "Probe.Sample.Api.csproj");
        var planPath = Path.Combine(sampleDir, "sample-plan.json");

        // Record original source checksums before touching anything
        var originalFiles = Directory.EnumerateFiles(sampleDir, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") &&
                        !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .ToDictionary(f => f, ChecksumUtility.ComputeFileSha256);

        var tempProbeHome = Path.Combine(Path.GetTempPath(), "probe-e2e-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempProbeHome);
        var previousProbeHome = Environment.GetEnvironmentVariable("PROBE_HOME");
        Environment.SetEnvironmentVariable("PROBE_HOME", tempProbeHome);

        try
        {
            // 1. Run original (uninstrumented) sample scenario for baseline output comparison
            var origDll = Path.Combine(sampleDir, "bin", "Debug", "net10.0", "Probe.Sample.Api.dll");
            Assert.True(File.Exists(origDll), $"Expected compiled sample assembly at {origDll}");
            var baselineOutput = await RunDotnetDllAsync(origDll, "--run-scenario");

            // 2. probe inspect --json
            var (inspectCode, inspectOut, inspectErr) = await RunCliAsync("inspect", sampleCsproj, "--json");
            Assert.True(inspectCode == ExitCodes.Success, $"inspect failed: {inspectErr}");
            using (var inspectDoc = JsonDocument.Parse(inspectOut))
            {
                var projects = inspectDoc.RootElement.GetProperty("projects");
                Assert.Equal(1, projects.GetArrayLength());
                Assert.Equal("Probe.Sample.Api", projects[0].GetProperty("name").GetString());
            }

            // 3. probe plan validate --json
            var (valCode, valOut, valErr) = await RunCliAsync("plan", "validate", planPath, "--json");
            Assert.True(valCode == ExitCodes.Success, $"plan validate failed: {valErr}");
            using (var valDoc = JsonDocument.Parse(valOut))
            {
                Assert.True(valDoc.RootElement.GetProperty("isValid").GetBoolean());
            }

            // 4. probe plan preview --json
            var (prevCode, prevOut, prevErr) = await RunCliAsync("plan", "preview", planPath, "--json");
            Assert.True(prevCode == ExitCodes.Success, $"plan preview failed: {prevErr}");
            using (var prevDoc = JsonDocument.Parse(prevOut))
            {
                Assert.True(prevDoc.RootElement.GetProperty("matchedProbeCount").GetInt32() >= 10);
            }

            // 5. probe instrument --json
            var workspaceDir = Path.Combine(tempProbeHome, "ws-sample");
            var (instCode, instOut, instErr) = await RunCliAsync("instrument", planPath, "--workspace", workspaceDir, "--json");
            Assert.True(instCode == ExitCodes.Success, $"instrument failed: {instErr}");
            using (var instDoc = JsonDocument.Parse(instOut))
            {
                Assert.True(instDoc.RootElement.GetProperty("succeeded").GetBoolean());
                Assert.True(instDoc.RootElement.GetProperty("instrumentedProbes").GetInt32() >= 10);
            }

            // Verify original source tree is 100% unchanged
            foreach (var (file, expectedHash) in originalFiles)
            {
                Assert.Equal(expectedHash, ChecksumUtility.ComputeFileSha256(file));
            }

            // 6. probe build --json
            var (buildCode, buildOut, buildErr) = await RunCliAsync("build", "--workspace", workspaceDir, "--json");
            Assert.True(buildCode == ExitCodes.Success, $"build failed (code {buildCode}): stdout={buildOut}\nstderr={buildErr}");
            using (var buildDoc = JsonDocument.Parse(buildOut))
            {
                Assert.True(buildDoc.RootElement.GetProperty("succeeded").GetBoolean());
                var builtDll = buildDoc.RootElement.GetProperty("builtOutputs").GetProperty("Probe.Sample.Api").GetString()!;
                Assert.True(File.Exists(builtDll));
                Assert.True(File.Exists(Path.ChangeExtension(builtDll, ".pdb")), "Expected PDB debugging symbols in isolated build.");
            }

            // 7. probe run --json -- --run-scenario
            var (runCode, runOut, runErr) = await RunCliAsync(
                "run", "--workspace", workspaceDir, "--scenario", "Load customer dashboard", "--json", "--", "--run-scenario");
            Assert.True(runCode == ExitCodes.Success, $"run failed: stdout={runOut}\nstderr={runErr}");

            string sessionId;
            using (var runDoc = JsonDocument.Parse(runOut))
            {
                Assert.Equal(0, runDoc.RootElement.GetProperty("exitCode").GetInt32());
                sessionId = runDoc.RootElement.GetProperty("sessionId").GetString()!;
                var instrumentedAppStdout = runDoc.RootElement.GetProperty("standardOutput").GetString()!.Trim();
                // Verify observable behavior of instrumented app is IDENTICAL to original!
                Assert.Equal(baselineOutput.Trim(), instrumentedAppStdout);
            }

            // 8. probe sessions list --json
            var (sessCode, sessOut, _) = await RunCliAsync("sessions", "list", "--json");
            Assert.Equal(ExitCodes.Success, sessCode);
            using (var sessDoc = JsonDocument.Parse(sessOut))
            {
                Assert.Contains(sessDoc.RootElement.EnumerateArray(),
                    e => e.GetProperty("sessionId").GetString() == sessionId);
            }

            // 9. probe analyze --session latest --json
            var (analyzeCode, analyzeOut, analyzeErr) = await RunCliAsync("analyze", "--session", "latest", "--json");
            Assert.True(analyzeCode == ExitCodes.Success, $"analyze failed: {analyzeErr}");
            using (var analyzeDoc = JsonDocument.Parse(analyzeOut))
            {
                var root = analyzeDoc.RootElement;
                Assert.Equal(sessionId, root.GetProperty("session").GetString());
                Assert.Equal("Load customer dashboard", root.GetProperty("scenario").GetString());

                var quality = root.GetProperty("quality");
                Assert.Equal(0, quality.GetProperty("droppedEvents").GetInt64());
                Assert.Equal(0, quality.GetProperty("incompleteSpans").GetInt32());
                Assert.Equal(0, quality.GetProperty("orphanSpans").GetInt32());

                var hotspots = root.GetProperty("hotspots").EnumerateArray().ToList();
                Assert.NotEmpty(hotspots);

                // Verify LoadDashboardAsync is top hotspot
                var loadDashboard = Assert.Single(hotspots, h => h.GetProperty("symbol").GetString() == "OrderDashboardService.LoadDashboardAsync");
                Assert.Equal(1, loadDashboard.GetProperty("calls").GetInt32());
                Assert.True(loadDashboard.GetProperty("durationMs").GetDouble() > 200);

                // Verify repeated service calls (cache miss) detected: 4 calls to GetCustomerDiscountAsync
                var discount = Assert.Single(hotspots, h => h.GetProperty("symbol").GetString() == "PricingService.GetCustomerDiscountAsync");
                Assert.Equal(4, discount.GetProperty("calls").GetInt32());

                // Verify parallel overlap + unexplained parent elapsed time on LoadEnrichedMetricsParallelAsync
                var parallel = Assert.Single(hotspots, h => h.GetProperty("symbol").GetString() == "OrderDashboardService.LoadEnrichedMetricsParallelAsync");
                Assert.True(parallel.GetProperty("parallelOverlapMs").GetDouble() > 15,
                    $"Expected parallelOverlapMs > 15ms for Task.WhenAll branches, got {parallel.GetProperty("parallelOverlapMs").GetDouble()}");
                Assert.True(parallel.GetProperty("unexplainedElapsedMs").GetDouble() >= 20,
                    $"Expected unexplainedElapsedMs >= 20ms for parent Task.Delay(35), got {parallel.GetProperty("unexplainedElapsedMs").GetDouble()}");

                // Verify exception and cancellation counts
                var audit = Assert.Single(hotspots, h => h.GetProperty("symbol").GetString() == "OrderDashboardService.FetchFailingAuditAsync");
                Assert.Equal(1, audit.GetProperty("exceptions").GetInt32());

                var cancel = Assert.Single(hotspots, h => h.GetProperty("symbol").GetString() == "OrderDashboardService.RunCancelableCheckAsync");
                Assert.Equal(1, cancel.GetProperty("cancellations").GetInt32());

                // Verify CPU/LINQ method captured
                Assert.Contains(hotspots, h => h.GetProperty("symbol").GetString() == "PricingService.ComputeOrderAnalytics");
            }

            // Verify exception message was NOT leaked into telemetry JSONL
            var rawJsonl = Directory.EnumerateFiles(Path.Combine(tempProbeHome, "sessions", sessionId), "events*.jsonl")
                .Select(File.ReadAllText)
                .First();
            Assert.DoesNotContain("Simulated audit failure", rawJsonl);
            Assert.Contains("System.InvalidOperationException", rawJsonl);

            // 10. probe tree / hotspots / query / export
            var (treeCode, treeOut, _) = await RunCliAsync("tree", "--session", "latest", "--depth", "4", "--json");
            Assert.Equal(ExitCodes.Success, treeCode);
            using (var treeDoc = JsonDocument.Parse(treeOut))
            {
                var treeRoots = treeDoc.RootElement.GetProperty("callTree").EnumerateArray().ToList();
                var topNode = Assert.Single(treeRoots);
                Assert.Equal("OrderDashboardService.LoadDashboardAsync", topNode.GetProperty("symbol").GetString());
                Assert.True(topNode.GetProperty("children").GetArrayLength() >= 9);
            }

            var (queryCode, queryOut, _) = await RunCliAsync("query", "--session", "latest", "--method", "*Discount*", "--json");
            Assert.Equal(ExitCodes.Success, queryCode);
            using (var queryDoc = JsonDocument.Parse(queryOut))
            {
                Assert.Equal(4, queryDoc.RootElement.GetProperty("matchedEventCount").GetInt32());
            }

            var (exportCode, exportOut, _) = await RunCliAsync("export", "--session", "latest", "--format", "markdown");
            Assert.Equal(ExitCodes.Success, exportCode);
            Assert.Contains("# Probe.NET Performance Report", exportOut);
            Assert.Contains("OrderDashboardService.LoadDashboardAsync", exportOut);

            // 11. probe clean --all --json
            var (cleanCode, cleanOut, _) = await RunCliAsync("clean", "--all", "--json");
            Assert.Equal(ExitCodes.Success, cleanCode);
            using (var cleanDoc = JsonDocument.Parse(cleanOut))
            {
                Assert.True(cleanDoc.RootElement.GetProperty("removedSessions").GetInt32() >= 1);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("PROBE_HOME", previousProbeHome);
            try
            {
                if (Directory.Exists(tempProbeHome))
                {
                    Directory.Delete(tempProbeHome, recursive: true);
                }
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    private static async Task<string> RunDotnetDllAsync(string dllPath, string args)
    {
        var psi = new ProcessStartInfo("dotnet", $"\"{dllPath}\" {args}")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        using var proc = Process.Start(psi)!;
        var stdout = await proc.StandardOutput.ReadToEndAsync();
        await proc.WaitForExitAsync();
        Assert.Equal(0, proc.ExitCode);
        return stdout;
    }
}
