using System.Diagnostics;
using System.Text.Json;
using Probe.Cli;
using Probe.Core.Json;
using Probe.Core.Planning;
using Probe.Core.Safety;
using Xunit;

namespace Probe.IntegrationTests;

[Collection("ProbeCliSerial")]
public sealed class WorkspaceSafetyIntegrationTests
{
    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunCliAsync(params string[] args)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var app = new ProbeCliApp(stdout, stderr);
        var exitCode = await app.RunAsync(args);
        return (exitCode, stdout.ToString(), stderr.ToString());
    }

    [Fact]
    public async Task P0_WorkspaceSafety_ProtectsUnrelatedSourceLinkedAndUnownedDirectories()
    {
        var root = Path.Combine(Path.GetTempPath(), "probe-p0-safety-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        var probeHome = Path.Combine(root, "probe-home");
        var sourceDir = Path.Combine(root, "src");
        var prefixSiblingWs = Path.Combine(root, "src-ws"); // shares textual prefix with "src"!
        var unrelatedDir = Path.Combine(root, "unrelated");
        var linkTargetDir = Path.Combine(root, "link-real-target");
        var junctionDir = Path.Combine(root, "link-junction");

        Directory.CreateDirectory(probeHome);
        Directory.CreateDirectory(sourceDir);
        Directory.CreateDirectory(unrelatedDir);
        Directory.CreateDirectory(linkTargetDir);

        // Create synthetic minimal C# project in sourceDir
        var csprojPath = Path.Combine(sourceDir, "MiniApp.csproj");
        var programPath = Path.Combine(sourceDir, "Program.cs");
        await File.WriteAllTextAsync(csprojPath, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(programPath, """
            namespace MiniApp;
            public static class Program
            {
                public static int Add(int a, int b) => a + b;
                public static void Main() => System.Console.WriteLine(Add(2, 3));
            }
            """);

        // Place sentinel files everywhere
        var sourceSentinel = Path.Combine(sourceDir, "KEEP_SOURCE.txt");
        var unrelatedSentinel = Path.Combine(unrelatedDir, "KEEP_UNRELATED.txt");
        var linkSentinel = Path.Combine(linkTargetDir, "KEEP_LINK_TARGET.txt");
        await File.WriteAllTextAsync(sourceSentinel, "SOURCE-INTACT");
        await File.WriteAllTextAsync(unrelatedSentinel, "UNRELATED-INTACT");
        await File.WriteAllTextAsync(linkSentinel, "LINK-TARGET-INTACT");

        // Create an unowned sibling inside managed workspaces and sessions directories
        var wsRoot = Path.Combine(probeHome, "workspaces");
        var sessionsRoot = Path.Combine(probeHome, "sessions");
        var unownedWsSibling = Path.Combine(wsRoot, "keep-my-notes");
        var unownedSessSibling = Path.Combine(sessionsRoot, "keep-my-export");
        Directory.CreateDirectory(unownedWsSibling);
        Directory.CreateDirectory(unownedSessSibling);
        var unownedWsSentinel = Path.Combine(unownedWsSibling, "NOTE.txt");
        var unownedSessSentinel = Path.Combine(unownedSessSibling, "EXPORT.txt");
        await File.WriteAllTextAsync(unownedWsSentinel, "UNOWNED-WS-INTACT");
        await File.WriteAllTextAsync(unownedSessSentinel, "UNOWNED-SESS-INTACT");

        var planPath = Path.Combine(root, "mini-plan.json");
        var validPlan = new InstrumentationPlan
        {
            Version = 1,
            Session = "mini-safe",
            Solution = csprojPath,
            Targets = [new TargetSelector { Project = "MiniApp", Method = "Add", Probes = [ProbeKindNames.Method] }]
        };
        await File.WriteAllTextAsync(planPath, JsonSerializer.Serialize(validPlan, ProbeJson.Pretty));

        var previousHome = Environment.GetEnvironmentVariable("PROBE_HOME");
        Environment.SetEnvironmentVariable("PROBE_HOME", probeHome);

        // Create a real Windows directory junction (no admin privileges required on Windows)
        var junctionCreated = TryCreateDirectoryJunction(junctionDir, linkTargetDir);

        try
        {
            void AssertAllSentinelsIntact()
            {
                Assert.Equal("SOURCE-INTACT", File.ReadAllText(sourceSentinel));
                Assert.Equal("UNRELATED-INTACT", File.ReadAllText(unrelatedSentinel));
                Assert.Equal("LINK-TARGET-INTACT", File.ReadAllText(linkSentinel));
                Assert.Equal("UNOWNED-WS-INTACT", File.ReadAllText(unownedWsSentinel));
                Assert.Equal("UNOWNED-SESS-INTACT", File.ReadAllText(unownedSessSentinel));
            }

            // 1. Instrument MUST refuse unrelated populated directory (nonzero + JSON refused:true)
            var (c1, o1, _) = await RunCliAsync("instrument", planPath, "--workspace", unrelatedDir, "--json");
            Assert.Equal(ExitCodes.UsageOrValidationError, c1);
            Assert.True(JsonDocument.Parse(o1).RootElement.GetProperty("refused").GetBoolean());
            AssertAllSentinelsIntact();

            // 2. Explicit clean MUST refuse unrelated populated directory
            var (c2, o2, _) = await RunCliAsync("clean", "--workspace", unrelatedDir, "--json");
            Assert.Equal(ExitCodes.UsageOrValidationError, c2);
            Assert.True(JsonDocument.Parse(o2).RootElement.GetProperty("refused").GetBoolean());
            AssertAllSentinelsIntact();

            // 3. Instrument MUST refuse source dir, parent of source dir, and nested dir inside source
            Assert.Equal(ExitCodes.UsageOrValidationError, (await RunCliAsync("instrument", planPath, "--workspace", sourceDir, "--json")).ExitCode);
            Assert.Equal(ExitCodes.UsageOrValidationError, (await RunCliAsync("instrument", planPath, "--workspace", root, "--json")).ExitCode);
            Assert.Equal(ExitCodes.UsageOrValidationError, (await RunCliAsync("instrument", planPath, "--workspace", Path.Combine(sourceDir, "nested-ws"), "--json")).ExitCode);
            AssertAllSentinelsIntact();

            // 4. Invalid session identifier in clean --session MUST fail safely
            var (badSessCode, badSessOut, _) = await RunCliAsync("clean", "--session", "../unrelated", "--json");
            Assert.Equal(ExitCodes.UsageOrValidationError, badSessCode);
            Assert.True(JsonDocument.Parse(badSessOut).RootElement.GetProperty("refused").GetBoolean());
            AssertAllSentinelsIntact();

            // 5. Junction/linked path MUST be refused on both instrument and clean
            if (junctionCreated)
            {
                var linkedChild = Path.Combine(junctionDir, "nested");
                Assert.Equal(ExitCodes.UsageOrValidationError, (await RunCliAsync("instrument", planPath, "--workspace", linkedChild, "--json")).ExitCode);
                Assert.Equal(ExitCodes.UsageOrValidationError, (await RunCliAsync("clean", "--workspace", junctionDir, "--json")).ExitCode);
                AssertAllSentinelsIntact();
            }

            // 6. Sibling sharing textual prefix ("src-ws" vs "src") MUST succeed!
            var (sibCode, sibOut, sibErr) = await RunCliAsync("instrument", planPath, "--workspace", prefixSiblingWs, "--json");
            Assert.True(sibCode == ExitCodes.Success, $"Prefix sibling workspace failed: {sibOut}\n{sibErr}");
            Assert.True(File.Exists(Path.Combine(prefixSiblingWs, WorkspaceOwnershipMarker.WorkspaceFileName)));
            AssertAllSentinelsIntact();

            // 7. Create a default managed workspace too
            var (managedCode, managedOut, managedErr) = await RunCliAsync("instrument", planPath, "--json");
            Assert.True(managedCode == ExitCodes.Success, $"Managed workspace failed: {managedOut}\n{managedErr}");
            var managedWs = Path.Combine(wsRoot, "mini-safe");
            Assert.True(Directory.Exists(managedWs));

            // 8. Valid rebuild of owned workspace succeeds via stage-and-swap!
            var (rebuildCode, _, rebuildErr) = await RunCliAsync("instrument", planPath, "--workspace", prefixSiblingWs, "--json");
            Assert.True(rebuildCode == ExitCodes.Success, $"Valid rebuild failed: {rebuildErr}");
            Assert.True(File.Exists(Path.Combine(prefixSiblingWs, "workspace-state.json")));

            // 9. Failed rebuild (broken source / invalid plan) retains existing owned workspace & unrelated files intact!
            var brokenPlanPath = Path.Combine(root, "broken-plan.json");
            var brokenPlan = new InstrumentationPlan
            {
                Version = 1,
                Session = "mini-safe",
                Solution = Path.Combine(root, "DoesNotExist.csproj"),
                Targets = [new TargetSelector { Project = "MiniApp", Method = "Add", Probes = [ProbeKindNames.Method] }]
            };
            await File.WriteAllTextAsync(brokenPlanPath, JsonSerializer.Serialize(brokenPlan, ProbeJson.Pretty));
            var (failRebuildCode, _, _) = await RunCliAsync("instrument", brokenPlanPath, "--workspace", prefixSiblingWs, "--json");
            Assert.NotEqual(ExitCodes.Success, failRebuildCode);
            Assert.True(File.Exists(Path.Combine(prefixSiblingWs, "workspace-state.json")), "Existing usable workspace must be retained after failed rebuild.");
            AssertAllSentinelsIntact();

            // 10. Bare `probe clean` MUST delete NOTHING!
            var (bareCode, bareOut, _) = await RunCliAsync("clean", "--json");
            Assert.Equal(ExitCodes.Success, bareCode);
            using (var doc = JsonDocument.Parse(bareOut))
            {
                Assert.True(doc.RootElement.GetProperty("previewOnly").GetBoolean());
                Assert.Equal(0, doc.RootElement.GetProperty("removedWorkspaces").GetInt32());
                Assert.Equal(0, doc.RootElement.GetProperty("removedSessions").GetInt32());
            }
            Assert.True(Directory.Exists(managedWs));
            Assert.True(Directory.Exists(prefixSiblingWs));
            AssertAllSentinelsIntact();

            // 11. Explicit `probe clean --workspace <owned>` removes ONLY that workspace
            var (expCleanCode, expCleanOut, _) = await RunCliAsync("clean", "--workspace", prefixSiblingWs, "--json");
            Assert.Equal(ExitCodes.Success, expCleanCode);
            Assert.Equal(1, JsonDocument.Parse(expCleanOut).RootElement.GetProperty("removedWorkspaces").GetInt32());
            Assert.False(Directory.Exists(prefixSiblingWs));
            Assert.True(Directory.Exists(managedWs));
            AssertAllSentinelsIntact();

            // 12. Bulk `probe clean --all` removes owned managed workspaces/sessions AND preserves unowned siblings!
            var (bulkCode, bulkOut, _) = await RunCliAsync("clean", "--all", "--json");
            Assert.Equal(ExitCodes.Success, bulkCode);
            using (var doc = JsonDocument.Parse(bulkOut))
            {
                Assert.Equal(1, doc.RootElement.GetProperty("removedWorkspaces").GetInt32());
                Assert.True(doc.RootElement.GetProperty("skippedUnowned").GetArrayLength() >= 2);
            }
            Assert.False(Directory.Exists(managedWs));
            AssertAllSentinelsIntact();
        }
        finally
        {
            Environment.SetEnvironmentVariable("PROBE_HOME", previousHome);
            if (junctionCreated && Directory.Exists(junctionDir))
            {
                try { Directory.Delete(junctionDir, recursive: false); } catch { }
            }
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static bool TryCreateDirectoryJunction(string junctionPath, string targetPath)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junctionPath}\" \"{targetPath}\"")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            p?.WaitForExit(3000);
            return p is { ExitCode: 0 } && Directory.Exists(junctionPath);
        }
        catch
        {
            return false;
        }
    }
}
