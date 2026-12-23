using System.Text.Json;
using Probe.Build;
using Probe.Cli;
using Probe.Collector;
using Probe.Core.Json;
using Probe.Core.Manifest;
using Probe.Runtime;
using Xunit;

namespace Probe.IntegrationTests;

[Collection("ProbeCliSerial")]
public sealed class CollectorWorkspacePipeTests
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
    public void WorkspacePipeInspector_ResolvesFromLaunchProfileAndPersistsToWorkspaceState()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "probe-wspipe-unit-" + Guid.NewGuid().ToString("N"));
        try
        {
            var projDir = Path.Combine(tempRoot, "src", "MyApp");
            Directory.CreateDirectory(projDir);
            File.WriteAllText(
                Path.Combine(projDir, "MyApp.csproj"),
                """<Project Sdk="Microsoft.NET.Sdk.Web"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""");

            var state = new WorkspaceState
            {
                Session = "pipe-unit",
                WorkspacePath = tempRoot,
                IsolatedSolutionPath = Path.Combine(tempRoot, "src", "MyApp.sln"),
                ManifestPath = Path.Combine(tempRoot, "probe-manifest.json")
            };
            File.WriteAllText(Path.Combine(tempRoot, "workspace-state.json"), JsonSerializer.Serialize(state, ProbeJson.Pretty));

            var prep = VisualStudioWorkflowPreparer.PrepareForVisualStudio(state, "custom-ws-pipe");
            Assert.Single(prep.UpdatedLaunchSettingsFiles);
            Assert.Equal("custom-ws-pipe", prep.PipePrefix);
            Assert.Equal("custom-ws-pipe-runtime", prep.RuntimePipeName);

            // Persisted in workspace-state.json
            var reloaded = IsolatedWorkspaceBuilder.LoadWorkspaceState(tempRoot);
            Assert.Equal("custom-ws-pipe", reloaded.CollectorPipePrefix);
            Assert.Equal("custom-ws-pipe-runtime", reloaded.CollectorRuntimePipe);

            // Auto-resolution without explicit --pipe picks up workspace pipe cleanly
            var autoResolved = WorkspacePipeInspector.Resolve(null, tempRoot);
            Assert.Equal("custom-ws-pipe", autoResolved.PipePrefix);
            Assert.Equal("custom-ws-pipe-runtime", autoResolved.RuntimePipe);
            Assert.Equal("workspace", autoResolved.PipeSource);
            Assert.False(autoResolved.PipeMismatch);
            Assert.Empty(autoResolved.Warnings);

            // Explicit mismatched --pipe produces mismatch + actionable warning
            var mismatched = WorkspacePipeInspector.Resolve("other-pipe", tempRoot);
            Assert.Equal("other-pipe", mismatched.PipePrefix);
            Assert.Equal("other-pipe-runtime", mismatched.RuntimePipe);
            Assert.Equal("explicit", mismatched.PipeSource);
            Assert.True(mismatched.PipeMismatch);
            Assert.Equal("custom-ws-pipe", mismatched.WorkspaceConfiguredPipePrefix);
            Assert.Equal("custom-ws-pipe-runtime", mismatched.WorkspaceConfiguredRuntimePipe);
            Assert.Contains(mismatched.Warnings, w =>
                w.Contains("other-pipe-runtime", StringComparison.Ordinal) &&
                w.Contains("custom-ws-pipe-runtime", StringComparison.Ordinal));
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void WorkspacePipeInspector_DetectsConflictingProfilesAndNonRuntimeSuffix()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "probe-wspipe-conflict-" + Guid.NewGuid().ToString("N"));
        try
        {
            var propsA = Path.Combine(tempRoot, "src", "ServiceA", "Properties");
            var propsB = Path.Combine(tempRoot, "src", "ServiceB", "Properties");
            Directory.CreateDirectory(propsA);
            Directory.CreateDirectory(propsB);

            File.WriteAllText(Path.Combine(propsA, "launchSettings.json"), """
                {
                  "profiles": {
                    "Probe.NET (Instrumented)": {
                      "commandName": "Project",
                      "environmentVariables": { "PROBE_COLLECTOR_PIPE": "pipe-a-runtime" }
                    }
                  }
                }
                """);
            File.WriteAllText(Path.Combine(propsB, "launchSettings.json"), """
                {
                  "profiles": {
                    "Probe.NET (Instrumented)": {
                      "commandName": "Project",
                      "environmentVariables": { "PROBE_COLLECTOR_PIPE": "pipe-b-runtime" }
                    }
                  }
                }
                """);

            var conflict = WorkspacePipeInspector.Resolve(null, tempRoot);
            Assert.True(conflict.PipeMismatch);
            Assert.Contains(conflict.Warnings, w =>
                w.Contains("pipe-a-runtime", StringComparison.Ordinal) &&
                w.Contains("pipe-b-runtime", StringComparison.Ordinal));

            // Replace ServiceB and set ServiceA to a raw pipe without -runtime suffix
            Directory.Delete(Path.Combine(tempRoot, "src", "ServiceB"), recursive: true);
            File.WriteAllText(Path.Combine(propsA, "launchSettings.json"), """
                {
                  "profiles": {
                    "Probe.NET (Instrumented)": {
                      "commandName": "Project",
                      "environmentVariables": { "PROBE_COLLECTOR_PIPE": "raw-custom-pipe" }
                    }
                  }
                }
                """);

            var nonRuntime = WorkspacePipeInspector.Resolve(null, tempRoot);
            Assert.True(nonRuntime.PipeMismatch);
            Assert.Equal("raw-custom-pipe", nonRuntime.WorkspaceConfiguredRuntimePipe);
            Assert.Null(nonRuntime.WorkspaceConfiguredPipePrefix);
            Assert.Contains(nonRuntime.Warnings, w =>
                w.Contains("raw-custom-pipe", StringComparison.Ordinal) &&
                w.Contains("-runtime", StringComparison.Ordinal));
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task CollectStartAndStatus_AutoResolvesWorkspacePipeAndReceivesEvents_WithoutExplicitPipe()
    {
        var repoRoot = FindRepoRoot();
        var planPath = Path.Combine(repoRoot, "samples", "Probe.Sample.Api", "sample-plan.json");

        var tempRoot = Path.Combine(Path.GetTempPath(), "probe-wspipe-e2e-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        var previousHome = Environment.GetEnvironmentVariable("PROBE_HOME");
        Environment.SetEnvironmentVariable("PROBE_HOME", tempRoot);

        var customPipePrefix = "probe-wsauto-" + Guid.NewGuid().ToString("N")[..8];
        var workspaceDir = Path.Combine(tempRoot, "ws-auto");

        var store = new SessionStore(Path.Combine(tempRoot, "sessions"));
        await using var server = new ProbeCollectorServer(store, customPipePrefix);
        server.Start();

        try
        {
            // 1. Instrument with --vs-profile and custom --pipe
            var (instCode, _, instErr) = await RunCliAsync(
                "instrument", planPath, "--workspace", workspaceDir, "--vs-profile", "--pipe", customPipePrefix, "--json");
            Assert.True(instCode == ExitCodes.Success, instErr);

            // 2. Start collector via CLI with --workspace ONLY (no --pipe!)
            var (startCode, startOut, startErr) = await RunCliAsync(
                "collect", "start", "--session", "auto-pipe-session", "--workspace", workspaceDir, "--json");
            Assert.True(startCode == ExitCodes.Success, $"collect start failed: {startOut}\n{startErr}");

            string sessionId;
            using (var doc = JsonDocument.Parse(startOut))
            {
                var root = doc.RootElement;
                Assert.True(root.GetProperty("ok").GetBoolean());
                Assert.Empty(root.GetProperty("warnings").EnumerateArray());
                var status = root.GetProperty("status");
                Assert.Equal(customPipePrefix, status.GetProperty("pipePrefix").GetString());
                Assert.Equal(customPipePrefix + "-control", status.GetProperty("controlPipe").GetString());
                Assert.Equal(customPipePrefix + "-runtime", status.GetProperty("runtimePipe").GetString());
                Assert.Equal("workspace", status.GetProperty("pipeSource").GetString());
                Assert.False(status.GetProperty("pipeMismatch").GetBoolean());
                sessionId = status.GetProperty("activeSessionId").GetString()!;
                Assert.False(string.IsNullOrWhiteSpace(sessionId));
            }

            // 3. Query status via CLI (no --pipe, only --workspace) and verify clear pipe + session reporting
            var (statusCode, statusOut, statusErr) = await RunCliAsync(
                "collect", "status", "--workspace", workspaceDir, "--json");
            Assert.True(statusCode == ExitCodes.Success, statusErr);
            using (var doc = JsonDocument.Parse(statusOut))
            {
                var root = doc.RootElement;
                var msg = root.GetProperty("message").GetString()!;
                Assert.Contains(customPipePrefix, msg, StringComparison.Ordinal);
                Assert.Contains(customPipePrefix + "-runtime", msg, StringComparison.Ordinal);
                Assert.Contains(sessionId, msg, StringComparison.Ordinal);
                Assert.Contains("workspace", msg, StringComparison.Ordinal);

                var status = root.GetProperty("status");
                Assert.Equal("recording", status.GetProperty("state").GetString());
                Assert.Equal(customPipePrefix, status.GetProperty("pipePrefix").GetString());
                Assert.Equal(sessionId, status.GetProperty("activeSessionId").GetString());
                Assert.Equal(Path.GetFullPath(workspaceDir), status.GetProperty("workspacePath").GetString());
                Assert.False(status.GetProperty("pipeMismatch").GetBoolean());
            }

            // 4. Connect ProbeRuntime using the exact PROBE_COLLECTOR_PIPE written into launchSettings.json
            var inspection = WorkspacePipeInspector.Inspect(workspaceDir);
            Assert.NotNull(inspection.ResolvedRuntimePipe);

            var manifestPath = Path.Combine(workspaceDir, "probe-manifest.json");
            var manifest = JsonSerializer.Deserialize<ProbeManifest>(await File.ReadAllTextAsync(manifestPath), ProbeJson.Pretty)!;
            var firstProbeId = manifest.Probes[0].ProbeId;

            ProbeRuntime.Configure(new ProbeRuntimeOptions
            {
                SessionId = sessionId,
                CollectorPipeName = inspection.ResolvedRuntimePipe,
                ManifestPath = manifestPath,
                Enabled = true
            });

            using (ProbeScope.Enter(firstProbeId)) { Thread.Sleep(5); }

            var received = await WaitUntilAsync(() => Task.FromResult(store.LoadSession(sessionId).Events.Count >= 1), TimeSpan.FromSeconds(5));
            Assert.True(received, "Expected collector auto-resolved from workspace to receive live runtime event.");

            // 5. Verify MCP probe_collect_control(status) and probe_probes_control(list) work with workspace ONLY (no pipe)
            var mcpRequests = string.Join('\n',
            [
                JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0",
                    id = 1,
                    method = "tools/call",
                    @params = new { name = "probe_collect_control", arguments = new { action = "status", workspace = workspaceDir } }
                }),
                JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0",
                    id = 2,
                    method = "tools/call",
                    @params = new { name = "probe_probes_control", arguments = new { action = "list", workspace = workspaceDir } }
                })
            ]);

            using var mcpIn = new StringReader(mcpRequests);
            using var mcpOut = new StringWriter();
            using var mcpErr = new StringWriter();
            var mcp = new ProbeMcpServer(mcpIn, mcpOut, mcpErr);
            await mcp.RunAsync();

            var mcpLines = mcpOut.ToString().Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(2, mcpLines.Length);

            using (var r1 = JsonDocument.Parse(mcpLines[0]))
            {
                var res = r1.RootElement.GetProperty("result");
                Assert.False(res.GetProperty("isError").GetBoolean());
                using var inner = JsonDocument.Parse(res.GetProperty("content")[0].GetProperty("text").GetString()!);
                Assert.Equal(customPipePrefix, inner.RootElement.GetProperty("status").GetProperty("pipePrefix").GetString());
                Assert.Equal(sessionId, inner.RootElement.GetProperty("status").GetProperty("activeSessionId").GetString());
                Assert.False(inner.RootElement.GetProperty("status").GetProperty("pipeMismatch").GetBoolean());
            }

            using (var r2 = JsonDocument.Parse(mcpLines[1]))
            {
                var res = r2.RootElement.GetProperty("result");
                Assert.False(res.GetProperty("isError").GetBoolean());
                using var inner = JsonDocument.Parse(res.GetProperty("content")[0].GetProperty("text").GetString()!);
                Assert.True(inner.RootElement.GetProperty("probes").GetArrayLength() >= 1);
            }

            await RunCliAsync("collect", "stop", "--workspace", workspaceDir, "--json");
        }
        finally
        {
            ProbeRuntime.FlushAndShutdown();
            Environment.SetEnvironmentVariable("PROBE_HOME", previousHome);
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task CollectStartAndStatus_WithMismatchedExplicitPipe_EmitsClearWarningEvenOnSubsequentStatus()
    {
        var repoRoot = FindRepoRoot();
        var planPath = Path.Combine(repoRoot, "samples", "Probe.Sample.Api", "sample-plan.json");

        var tempRoot = Path.Combine(Path.GetTempPath(), "probe-wspipe-mismatch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        var previousHome = Environment.GetEnvironmentVariable("PROBE_HOME");
        Environment.SetEnvironmentVariable("PROBE_HOME", tempRoot);

        var workspacePipePrefix = "probe-ws-cfg-" + Guid.NewGuid().ToString("N")[..8];
        var differentPipePrefix = "probe-ws-other-" + Guid.NewGuid().ToString("N")[..8];
        var workspaceDir = Path.Combine(tempRoot, "ws-mismatch");

        var store = new SessionStore(Path.Combine(tempRoot, "sessions"));
        await using var server = new ProbeCollectorServer(store, differentPipePrefix);
        server.Start();

        try
        {
            var (instCode, _, instErr) = await RunCliAsync(
                "instrument", planPath, "--workspace", workspaceDir, "--vs-profile", "--pipe", workspacePipePrefix, "--json");
            Assert.True(instCode == ExitCodes.Success, instErr);

            // Start collector explicitly on a DIFFERENT pipe than the workspace launch profile
            var (startCode, startOut, startErr) = await RunCliAsync(
                "collect", "start", "--session", "mismatch-test", "--workspace", workspaceDir, "--pipe", differentPipePrefix, "--json");
            Assert.True(startCode == ExitCodes.Success, startErr);

            // stderr must contain warning even in --json mode
            Assert.Contains("WARN:", startErr, StringComparison.Ordinal);
            Assert.Contains("Pipe mismatch", startErr, StringComparison.Ordinal);

            using (var doc = JsonDocument.Parse(startOut))
            {
                var root = doc.RootElement;
                var status = root.GetProperty("status");
                Assert.True(status.GetProperty("pipeMismatch").GetBoolean());
                Assert.Equal("explicit", status.GetProperty("pipeSource").GetString());
                Assert.Equal(differentPipePrefix + "-runtime", status.GetProperty("runtimePipe").GetString());
                Assert.Equal(workspacePipePrefix + "-runtime", status.GetProperty("workspaceConfiguredRuntimePipe").GetString());

                var warnings = root.GetProperty("warnings").EnumerateArray().Select(e => e.GetString()!).ToList();
                Assert.Contains(warnings, w =>
                    w.Contains(differentPipePrefix + "-runtime", StringComparison.Ordinal) &&
                    w.Contains(workspacePipePrefix + "-runtime", StringComparison.Ordinal));
            }

            // Subsequent `collect status --pipe <differentPipe>` WITHOUT --workspace still detects active session's workspace mismatch!
            var (statusCode, statusOut, statusErr) = await RunCliAsync(
                "collect", "status", "--pipe", differentPipePrefix, "--json");
            Assert.True(statusCode == ExitCodes.Success, statusErr);

            using (var doc = JsonDocument.Parse(statusOut))
            {
                var root = doc.RootElement;
                var status = root.GetProperty("status");
                Assert.True(status.GetProperty("pipeMismatch").GetBoolean());
                Assert.Equal(workspacePipePrefix + "-runtime", status.GetProperty("workspaceConfiguredRuntimePipe").GetString());
                Assert.Contains("PIPE MISMATCH", root.GetProperty("message").GetString()!, StringComparison.Ordinal);
                Assert.NotEmpty(root.GetProperty("warnings").EnumerateArray());
            }

            await RunCliAsync("collect", "stop", "--pipe", differentPipePrefix, "--json");
        }
        finally
        {
            Environment.SetEnvironmentVariable("PROBE_HOME", previousHome);
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task CollectStatus_WhenCollectorOffline_ReportsExactQueriedPipeInJsonAndHumanModes()
    {
        var missingPipe = "probe-offline-" + Guid.NewGuid().ToString("N")[..10];

        var (jsonCode, jsonOut, _) = await RunCliAsync("collect", "status", "--pipe", missingPipe, "--json");
        Assert.Equal(ExitCodes.RuntimeError, jsonCode);
        using (var doc = JsonDocument.Parse(jsonOut))
        {
            var root = doc.RootElement;
            Assert.False(root.GetProperty("ok").GetBoolean());
            Assert.Contains(missingPipe, root.GetProperty("message").GetString()!, StringComparison.Ordinal);
            Assert.Contains(missingPipe + "-control", root.GetProperty("message").GetString()!, StringComparison.Ordinal);
            var status = root.GetProperty("status");
            Assert.Equal("offline", status.GetProperty("state").GetString());
            Assert.Equal(missingPipe, status.GetProperty("pipePrefix").GetString());
            Assert.Equal("explicit", status.GetProperty("pipeSource").GetString());
        }

        var (humanCode, _, humanErr) = await RunCliAsync("collect", "status", "--pipe", missingPipe);
        Assert.Equal(ExitCodes.RuntimeError, humanCode);
        Assert.Contains(missingPipe, humanErr, StringComparison.Ordinal);
        Assert.Contains(missingPipe + "-runtime", humanErr, StringComparison.Ordinal);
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
