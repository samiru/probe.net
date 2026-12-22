using System.Diagnostics;
using System.Text.Json;
using Probe.Cli;
using Probe.Core.Json;
using Probe.Core.Planning;
using Xunit;

namespace Probe.IntegrationTests;

[Collection("ProbeCliSerial")]
public sealed class FineGrainedInvestigationTests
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
    public async Task Phase3_IterativeDrillDown_ExplainsParentDelayAndAggregatesLoopMetrics()
    {
        var repoRoot = FindRepoRoot();
        var sampleDir = Path.Combine(repoRoot, "samples", "Probe.Sample.Api");
        var sampleCsproj = Path.Combine(sampleDir, "Probe.Sample.Api.csproj");
        var origDll = Path.Combine(sampleDir, "bin", "Debug", "net10.0", "Probe.Sample.Api.dll");

        var tempRoot = Path.Combine(Path.GetTempPath(), "probe-p3-e2e-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        var previousHome = Environment.GetEnvironmentVariable("PROBE_HOME");
        Environment.SetEnvironmentVariable("PROBE_HOME", tempRoot);

        try
        {
            var baselineOutput = await RunDotnetDllAsync(origDll, "--run-scenario");

            // Create a Phase 3 drill-down plan combining broad method probes with targeted fine-grained probes
            var plan = new InstrumentationPlan
            {
                Version = 1,
                Session = "phase3-drilldown",
                Solution = sampleCsproj,
                Targets =
                [
                    new TargetSelector
                    {
                        Project = "Probe.Sample.Api",
                        Namespace = "Probe.Sample.Api.Services",
                        Probes = [ProbeKindNames.Method]
                    },
                    new TargetSelector
                    {
                        Project = "Probe.Sample.Api",
                        Type = "Probe.Sample.Api.Services.OrderDashboardService",
                        Method = "LoadEnrichedMetricsParallelAsync",
                        Probes = [ProbeKindNames.Await]
                    },
                    new TargetSelector
                    {
                        Project = "Probe.Sample.Api",
                        Type = "Probe.Sample.Api.Services.PricingService",
                        Method = "ComputeOrderAnalytics",
                        Probes = [ProbeKindNames.Loop, ProbeKindNames.Invocation]
                    },
                    new TargetSelector
                    {
                        Project = "Probe.Sample.Api",
                        Type = "Probe.Sample.Api.Services.PricingService",
                        Method = "GetCustomerDiscountAsync",
                        Probes = [ProbeKindNames.Branch, ProbeKindNames.Await]
                    }
                ]
            };

            var planPath = Path.Combine(tempRoot, "phase3-plan.json");
            await File.WriteAllTextAsync(planPath, JsonSerializer.Serialize(plan, ProbeJson.Pretty));

            var workspaceDir = Path.Combine(tempRoot, "ws-p3");
            var (instCode, instOut, instErr) = await RunCliAsync("instrument", planPath, "--workspace", workspaceDir, "--json");
            Assert.True(instCode == ExitCodes.Success, $"instrument failed: {instOut}\n{instErr}");

            var (buildCode, buildOut, buildErr) = await RunCliAsync("build", "--workspace", workspaceDir, "--json");
            Assert.True(buildCode == ExitCodes.Success, $"build failed: {buildOut}\n{buildErr}");

            var (runCode, runOut, runErr) = await RunCliAsync("run", "--workspace", workspaceDir, "--scenario", "Phase 3 drill-down", "--json", "--", "--run-scenario");
            Assert.True(runCode == ExitCodes.Success, $"run failed: {runOut}\n{runErr}");

            using (var runDoc = JsonDocument.Parse(runOut))
            {
                Assert.Equal(0, runDoc.RootElement.GetProperty("exitCode").GetInt32());
                Assert.Equal(baselineOutput.Trim(), runDoc.RootElement.GetProperty("standardOutput").GetString()!.Trim());
            }

            var (analyzeCode, analyzeOut, analyzeErr) = await RunCliAsync("analyze", "--session", "latest", "--top", "50", "--json");
            Assert.True(analyzeCode == ExitCodes.Success, $"analyze failed: {analyzeErr}");

            using var doc = JsonDocument.Parse(analyzeOut);
            var hotspots = doc.RootElement.GetProperty("hotspots").EnumerateArray().ToList();

            // 1. LoadEnrichedMetricsParallelAsync's unexplained parent delay (Task.Delay(35)) is now EXPLAINED by an await probe!
            var delayAwait = hotspots.FirstOrDefault(h =>
                h.GetProperty("probeKind").GetString() == "await" &&
                h.GetProperty("symbol").GetString()!.Contains("LoadEnrichedMetricsParallelAsync") &&
                h.GetProperty("symbol").GetString()!.Contains("Delay"));
            Assert.NotEqual(JsonValueKind.Undefined, delayAwait.ValueKind);
            Assert.True(delayAwait.GetProperty("durationMs").GetDouble() >= 20,
                $"Expected Task.Delay(35) await probe >= 20ms, got {delayAwait.GetProperty("durationMs").GetDouble()}");

            var parallelMethod = Assert.Single(hotspots, h =>
                h.GetProperty("probeKind").GetString() == "method" &&
                h.GetProperty("symbol").GetString() == "OrderDashboardService.LoadEnrichedMetricsParallelAsync");
            // Because both awaits (Task.WhenAll + Task.Delay(35)) are now instrumented, unexplained time drops to near 0!
            Assert.True(parallelMethod.GetProperty("unexplainedElapsedMs").GetDouble() < 20,
                $"Expected unexplainedElapsedMs < 20ms after await drill-down, got {parallelMethod.GetProperty("unexplainedElapsedMs").GetDouble()}");

            // 2. ComputeOrderAnalytics loop probe aggregated all 40 iterations into 1 loop event!
            var loopHotspot = Assert.Single(hotspots, h =>
                h.GetProperty("probeKind").GetString() == "loop" &&
                h.GetProperty("symbol").GetString()!.Contains("ComputeOrderAnalytics"));
            Assert.Equal(1, loopHotspot.GetProperty("calls").GetInt32());
            Assert.Equal(40, loopHotspot.GetProperty("totalIterations").GetInt64());

            // 3. Invocation probes inside ComputeOrderAnalytics fired across the 40 passes (e.g. Enumerable.Count / Sum / Max / ToList)
            Assert.Contains(hotspots, h =>
                h.GetProperty("probeKind").GetString() == "invocation" &&
                h.GetProperty("symbol").GetString()!.Contains("ComputeOrderAnalytics") &&
                h.GetProperty("calls").GetInt32() == 40);

            // 4. Discount method await probe fired 4 times (4 cache misses!)
            var discountAwait = Assert.Single(hotspots, h =>
                h.GetProperty("probeKind").GetString() == "await" &&
                h.GetProperty("symbol").GetString()!.Contains("GetCustomerDiscountAsync"));
            Assert.Equal(4, discountAwait.GetProperty("calls").GetInt32());
        }
        finally
        {
            Environment.SetEnvironmentVariable("PROBE_HOME", previousHome);
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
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
