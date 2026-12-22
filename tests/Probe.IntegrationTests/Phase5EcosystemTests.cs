using System.Text.Json;
using Probe.Cli;
using Probe.Core.Diagnostics;
using Probe.Core.Json;
using Xunit;

namespace Probe.IntegrationTests;

[Collection("ProbeCliSerial")]
public sealed class Phase5EcosystemTests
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
    public async Task McpServer_HandlesInitializeToolsListAndToolCallOverJsonRpc()
    {
        var repoRoot = FindRepoRoot();
        var samplePlan = Path.Combine(repoRoot, "samples", "Probe.Sample.Api", "sample-plan.json");

        var requests = string.Join('\n',
        [
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""",
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
            """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""",
            JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 3,
                method = "tools/call",
                @params = new
                {
                    name = "probe_plan_validate",
                    arguments = new { planPath = samplePlan }
                }
            })
        ]);

        using var input = new StringReader(requests);
        using var output = new StringWriter();
        using var stderr = new StringWriter();

        var server = new ProbeMcpServer(input, output, stderr);
        await server.RunAsync();

        var lines = output.ToString()
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(3, lines.Length); // 3 responses (notification produces no response)

        using (var initDoc = JsonDocument.Parse(lines[0]))
        {
            Assert.Equal("probe-net", initDoc.RootElement.GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString());
        }

        using (var listDoc = JsonDocument.Parse(lines[1]))
        {
            var tools = listDoc.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray().ToList();
            Assert.True(tools.Count >= 14);
            Assert.Contains(tools, t => t.GetProperty("name").GetString() == "probe_analyze");
            Assert.Contains(tools, t => t.GetProperty("name").GetString() == "probe_probes_control");
        }

        using (var callDoc = JsonDocument.Parse(lines[2]))
        {
            var res = callDoc.RootElement.GetProperty("result");
            Assert.False(res.GetProperty("isError").GetBoolean());
            var text = res.GetProperty("content")[0].GetProperty("text").GetString()!;
            using var inner = JsonDocument.Parse(text);
            Assert.True(inner.RootElement.GetProperty("isValid").GetBoolean());
        }
    }

    [Fact]
    public async Task RuntimeDiagnosticsAndPlaywrightCorrelation_IntegrateEndToEnd()
    {
        var repoRoot = FindRepoRoot();
        var planPath = Path.Combine(repoRoot, "samples", "Probe.Sample.Api", "sample-plan.json");

        var tempRoot = Path.Combine(Path.GetTempPath(), "probe-p5-e2e-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        var previousHome = Environment.GetEnvironmentVariable("PROBE_HOME");
        Environment.SetEnvironmentVariable("PROBE_HOME", tempRoot);

        try
        {
            var workspaceDir = Path.Combine(tempRoot, "ws-p5");
            var (instCode, _, instErr) = await RunCliAsync("instrument", planPath, "--workspace", workspaceDir, "--json");
            Assert.True(instCode == ExitCodes.Success, instErr);

            var (buildCode, buildOut, buildErr) = await RunCliAsync("build", "--workspace", workspaceDir, "--json");
            Assert.True(buildCode == ExitCodes.Success, $"{buildOut}\n{buildErr}");

            // Run with --diagnostics enabled!
            var (runCode, runOut, runErr) = await RunCliAsync(
                "run", "--workspace", workspaceDir, "--diagnostics", "--scenario", "Diagnostics + Playwright", "--json", "--", "--run-scenario");
            Assert.True(runCode == ExitCodes.Success, $"{runOut}\n{runErr}");

            var sessionId = JsonDocument.Parse(runOut).RootElement.GetProperty("sessionId").GetString()!;

            // Import Playwright browser paint measurement
            var pwFile = Path.Combine(tempRoot, "playwright-run.json");
            var now = DateTime.UtcNow;
            var measurement = new BrowserPaintMeasurement
            {
                Scenario = "Load customer dashboard",
                Url = "https://localhost:5001/events/42",
                ActionStartUtc = now.AddMilliseconds(-620),
                PaintCompleteUtc = now,
                ActionToPaintMs = 620.0,
                FirstContentfulPaintMs = 180.0,
                LargestContentfulPaintMs = 620.0,
                BrowserName = "chromium"
            };
            await File.WriteAllTextAsync(pwFile, JsonSerializer.Serialize(measurement, ProbeJson.Pretty));

            var (pwCode, pwOut, pwErr) = await RunCliAsync("playwright", "import", pwFile, "--session", sessionId, "--json");
            Assert.True(pwCode == ExitCodes.Success, pwErr);
            Assert.Equal(1, JsonDocument.Parse(pwOut).RootElement.GetProperty("importedCount").GetInt32());

            // Analyze session and verify BOTH runtimeDiagnostics AND browserCorrelations!
            var (anCode, anOut, anErr) = await RunCliAsync("analyze", "--session", sessionId, "--json");
            Assert.True(anCode == ExitCodes.Success, anErr);

            using var doc = JsonDocument.Parse(anOut);
            var root = doc.RootElement;

            var rtDiag = root.GetProperty("runtimeDiagnostics");
            Assert.NotEqual(JsonValueKind.Null, rtDiag.ValueKind);
            Assert.True(rtDiag.GetProperty("sampleCount").GetInt32() >= 2);
            Assert.True(rtDiag.GetProperty("peakGcHeapMb").GetDouble() > 0);
            Assert.True(rtDiag.GetProperty("peakThreadPoolThreads").GetInt64() >= 1);

            var browserCorrs = root.GetProperty("browserCorrelations").EnumerateArray().ToList();
            var corr = Assert.Single(browserCorrs);
            Assert.Equal(620.0, corr.GetProperty("browserActionToPaintMs").GetDouble());
            Assert.True(corr.GetProperty("serverMeasuredMs").GetDouble() > 100);
            Assert.True(corr.GetProperty("clientAndNetworkDeltaMs").GetDouble() >= 0);

            // Verify Playwright markers appear in timeline
            var (tlCode, tlOut, _) = await RunCliAsync("timeline", "--session", sessionId, "--json");
            Assert.Equal(ExitCodes.Success, tlCode);
            using var tlDoc = JsonDocument.Parse(tlOut);
            var entries = tlDoc.RootElement.GetProperty("entries").EnumerateArray().ToList();
            Assert.Contains(entries, e => e.GetProperty("kind").GetString() == "marker" &&
                                          e.GetProperty("markerName").GetString()!.Contains("Playwright:Load customer dashboard"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("PROBE_HOME", previousHome);
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }
}
