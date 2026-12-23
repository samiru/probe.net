using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Probe.Analysis;
using Probe.Build;
using Probe.Collector;
using Probe.Core.Collector;
using Probe.Core.Diagnostics;
using Probe.Core.Json;
using Probe.Core.Planning;
using Probe.Core.Safety;
using Probe.Roslyn;

namespace Probe.Cli;

public static class ExitCodes
{
    public const int Success = 0;
    public const int RuntimeError = 1;
    public const int UsageOrValidationError = 2;
    public const int BuildOrCompilationError = 3;
}

public sealed class ProbeCliApp
{
    private readonly TextWriter _stdout;
    private readonly TextWriter _stderr;

    public ProbeCliApp(TextWriter? stdout = null, TextWriter? stderr = null)
    {
        _stdout = stdout ?? Console.Out;
        _stderr = stderr ?? Console.Error;
    }

    public async Task<int> RunAsync(string[] args, CancellationToken cancellationToken = default)
    {
        var parsed = CommandLineParser.Parse(args);
        var jsonMode = parsed.HasFlag("--json");

        if (parsed.Positionals.Count == 0 || parsed.HasFlag("--help"))
        {
            PrintHelp();
            return ExitCodes.Success;
        }

        if (parsed.HasFlag("--version"))
        {
            _stdout.WriteLine("probe 0.5.0-phase5");
            return ExitCodes.Success;
        }

        var command = parsed.Positionals[0].ToLowerInvariant();
        try
        {
            return command switch
            {
                "inspect" => await HandleInspectAsync(parsed, jsonMode, cancellationToken),
                "symbols" => await HandleSymbolsAsync(parsed, jsonMode, cancellationToken),
                "plan" => await HandlePlanAsync(parsed, jsonMode, cancellationToken),
                "instrument" => await HandleInstrumentAsync(parsed, jsonMode, cancellationToken),
                "prepare-vs" => HandlePrepareVs(parsed, jsonMode),
                "build" => await HandleBuildAsync(parsed, jsonMode, cancellationToken),
                "run" => await HandleRunAsync(parsed, jsonMode, cancellationToken),
                "collect" => await HandleCollectAsync(parsed, jsonMode, cancellationToken),
                "probes" => await HandleProbesAsync(parsed, jsonMode, cancellationToken),
                "playwright" => HandlePlaywright(parsed, jsonMode),
                "mcp" => await HandleMcpAsync(cancellationToken),
                "sessions" => HandleSessions(parsed, jsonMode),
                "analyze" => HandleAnalyze(parsed, jsonMode),
                "tree" => HandleTree(parsed, jsonMode),
                "hotspots" => HandleHotspots(parsed, jsonMode),
                "timeline" => HandleTimeline(parsed, jsonMode),
                "compare" => HandleCompare(parsed, jsonMode),
                "query" => HandleQuery(parsed, jsonMode),
                "export" => HandleExport(parsed),
                "clean" => HandleClean(parsed, jsonMode),
                _ => UnknownCommand(command)
            };
        }
        catch (WorkspaceSafetyException ex)
        {
            _stderr.WriteLine($"Safety refusal [{ex.ReasonCode}]: {ex.Message}");
            if (jsonMode)
            {
                WriteJson(new { refused = true, reasonCode = ex.ReasonCode, error = ex.Message });
            }
            return ExitCodes.UsageOrValidationError;
        }
        catch (Exception ex)
        {
            _stderr.WriteLine($"Error: {ex.Message}");
            if (jsonMode)
            {
                WriteJson(new { error = ex.Message, type = ex.GetType().Name });
            }
            return ExitCodes.RuntimeError;
        }
    }

    private async Task<int> HandleInspectAsync(ParsedArgs parsed, bool jsonMode, CancellationToken ct)
    {
        if (parsed.Positionals.Count < 2)
        {
            _stderr.WriteLine("Usage: probe inspect <solution-or-project> [--project <filter>] [--json]");
            return ExitCodes.UsageOrValidationError;
        }

        var engine = new RoslynInstrumentationEngine();
        var result = await engine.InspectAsync(parsed.Positionals[1], parsed.GetOption("--project"), ct);

        if (jsonMode)
        {
            WriteJson(result);
            return ExitCodes.Success;
        }

        _stdout.WriteLine($"Solution: {result.SolutionPath}");
        foreach (var proj in result.Projects)
        {
            var methodCount = proj.Types.Sum(t => t.Methods.Count);
            var instrumentable = proj.Types.Sum(t => t.Methods.Count(m => m.Instrumentable));
            _stdout.WriteLine($"  Project: {proj.Name} ({proj.Types.Count} types, {methodCount} methods, {instrumentable} instrumentable)");
        }
        foreach (var diag in result.Diagnostics)
        {
            _stderr.WriteLine($"  Diagnostic: {diag}");
        }
        return ExitCodes.Success;
    }

    private async Task<int> HandleSymbolsAsync(ParsedArgs parsed, bool jsonMode, CancellationToken ct)
    {
        var projectArg = parsed.GetOption("--project");
        var solutionArg = parsed.GetOption("--solution");
        var entryPath = solutionArg ?? projectArg;

        if (string.IsNullOrWhiteSpace(entryPath))
        {
            _stderr.WriteLine("Usage: probe symbols --project <path-or-name> [--solution <path>] [--json]");
            return ExitCodes.UsageOrValidationError;
        }

        var filter = solutionArg is not null ? projectArg : null;
        var engine = new RoslynInstrumentationEngine();
        var result = await engine.InspectAsync(entryPath, filter, ct);

        if (jsonMode)
        {
            WriteJson(result.Projects);
            return ExitCodes.Success;
        }

        foreach (var proj in result.Projects)
        {
            _stdout.WriteLine($"Project {proj.Name}:");
            foreach (var type in proj.Types)
            {
                foreach (var m in type.Methods)
                {
                    var status = m.Instrumentable ? "ok" : $"skip:{m.SkipReasonCode}";
                    _stdout.WriteLine($"  [{status}] {m.Signature} ({m.RelativeFilePath}:{m.StartLine})");
                }
            }
        }
        return ExitCodes.Success;
    }

    private async Task<int> HandlePlanAsync(ParsedArgs parsed, bool jsonMode, CancellationToken ct)
    {
        if (parsed.Positionals.Count < 3)
        {
            _stderr.WriteLine("Usage: probe plan <validate|preview> <plan.json> [--json]");
            return ExitCodes.UsageOrValidationError;
        }

        var sub = parsed.Positionals[1].ToLowerInvariant();
        var planPath = Path.GetFullPath(parsed.Positionals[2]);
        if (!File.Exists(planPath))
        {
            _stderr.WriteLine($"Plan file not found: '{planPath}'.");
            return ExitCodes.UsageOrValidationError;
        }

        var planText = await File.ReadAllTextAsync(planPath, ct);
        var plan = JsonSerializer.Deserialize<InstrumentationPlan>(planText, ProbeJson.Pretty);
        var planDir = Path.GetDirectoryName(planPath) ?? Environment.CurrentDirectory;
        var validation = PlanValidator.Validate(plan, planDir);

        if (sub == "validate")
        {
            if (jsonMode)
            {
                WriteJson(validation);
            }
            else
            {
                _stdout.WriteLine(validation.IsValid ? "Plan is valid." : "Plan validation failed.");
                foreach (var err in validation.Errors)
                {
                    _stderr.WriteLine($"  ERROR: {err}");
                }
                foreach (var warn in validation.Warnings)
                {
                    _stderr.WriteLine($"  WARN: {warn}");
                }
            }

            return validation.IsValid ? ExitCodes.Success : ExitCodes.UsageOrValidationError;
        }

        if (sub == "preview")
        {
            if (!validation.IsValid || plan is null)
            {
                foreach (var err in validation.Errors)
                {
                    _stderr.WriteLine($"  ERROR: {err}");
                }
                if (jsonMode)
                {
                    WriteJson(validation);
                }
                return ExitCodes.UsageOrValidationError;
            }

            var engine = new RoslynInstrumentationEngine();
            var preview = await engine.PreviewPlanAsync(plan, planDir, ct);
            preview.Warnings.AddRange(validation.Warnings);

            if (jsonMode)
            {
                WriteJson(preview);
                return ExitCodes.Success;
            }

            _stdout.WriteLine($"Plan Preview — Session '{preview.Session}'");
            _stdout.WriteLine($"  Matched probes: {preview.MatchedProbeCount}");
            _stdout.WriteLine($"  Skipped targets: {preview.SkippedTargetCount}");
            foreach (var p in preview.MatchedProbes)
            {
                _stdout.WriteLine($"  + [{p.ProbeId}] {p.Signature} ({p.RelativeFilePath}:{p.StartLine})");
            }
            foreach (var s in preview.SkippedTargets)
            {
                _stdout.WriteLine($"  - [SKIP:{s.ReasonCode}] {s.SymbolDisplay} ({s.FilePath}:{s.Line}) — {s.Reason}");
            }
            return ExitCodes.Success;
        }

        _stderr.WriteLine($"Unknown plan subcommand '{sub}'. Expected 'validate' or 'preview'.");
        return ExitCodes.UsageOrValidationError;
    }

    private async Task<int> HandleInstrumentAsync(ParsedArgs parsed, bool jsonMode, CancellationToken ct)
    {
        if (parsed.Positionals.Count < 2)
        {
            _stderr.WriteLine("Usage: probe instrument <plan.json> [--workspace <dir>] [--json]");
            return ExitCodes.UsageOrValidationError;
        }

        var builder = new IsolatedWorkspaceBuilder();
        var result = await builder.CreateInstrumentedWorkspaceAsync(
            parsed.Positionals[1],
            parsed.GetOption("--workspace"),
            ct);

        if (result.CompilationErrors.Count > 0)
        {
            foreach (var err in result.CompilationErrors)
            {
                _stderr.WriteLine($"Compilation error: {err}");
            }
            if (jsonMode)
            {
                WriteJson(new { succeeded = false, compilationErrors = result.CompilationErrors, warnings = result.Warnings });
            }
            return ExitCodes.BuildOrCompilationError;
        }

        VisualStudioPrepResult? vsPrep = null;
        if (parsed.HasFlag("--vs-profile"))
        {
            vsPrep = VisualStudioWorkflowPreparer.PrepareForVisualStudio(result.State, parsed.GetOption("--pipe"));
        }

        if (jsonMode)
        {
            WriteJson(new
            {
                succeeded = true,
                session = result.State.Session,
                workspacePath = result.State.WorkspacePath,
                isolatedSolutionPath = result.State.IsolatedSolutionPath,
                manifestPath = result.State.ManifestPath,
                instrumentedProbes = result.Manifest.Probes.Count,
                skippedTargets = result.Manifest.Skipped.Count,
                visualStudio = vsPrep,
                warnings = result.Warnings
            });
            return ExitCodes.Success;
        }

        _stdout.WriteLine($"Instrumented workspace created: {result.State.WorkspacePath}");
        _stdout.WriteLine($"  Session: {result.State.Session}");
        _stdout.WriteLine($"  Probes inserted: {result.Manifest.Probes.Count}");
        _stdout.WriteLine($"  Skipped targets: {result.Manifest.Skipped.Count}");
        if (vsPrep is not null)
        {
            _stdout.WriteLine($"  Visual Studio launch profiles updated: {vsPrep.UpdatedLaunchSettingsFiles.Count}");
            _stdout.WriteLine(vsPrep.Instructions);
        }
        foreach (var w in result.Warnings)
        {
            _stderr.WriteLine($"  WARN: {w}");
        }
        return ExitCodes.Success;
    }

    private int HandlePrepareVs(ParsedArgs parsed, bool jsonMode)
    {
        var workspacePath = ResolveWorkspacePath(parsed);
        var state = IsolatedWorkspaceBuilder.LoadWorkspaceState(workspacePath);
        var prep = VisualStudioWorkflowPreparer.PrepareForVisualStudio(state, parsed.GetOption("--pipe"));

        if (jsonMode)
        {
            WriteJson(prep);
            return ExitCodes.Success;
        }

        _stdout.WriteLine($"Visual Studio F5 workflow prepared for: {prep.IsolatedSolutionPath}");
        _stdout.WriteLine($"  Launch profile: {VisualStudioWorkflowPreparer.LaunchProfileName}");
        _stdout.WriteLine($"  Updated launchSettings.json files: {prep.UpdatedLaunchSettingsFiles.Count}");
        _stdout.WriteLine(prep.Instructions);
        return ExitCodes.Success;
    }

    private async Task<int> HandleBuildAsync(ParsedArgs parsed, bool jsonMode, CancellationToken ct)
    {
        var workspacePath = ResolveWorkspacePath(parsed);
        var noRestore = parsed.HasFlag("--no-restore");

        var builder = new IsolatedWorkspaceBuilder();
        var result = await builder.BuildWorkspaceAsync(workspacePath, noRestore, ct);

        if (result.StaleFiles.Count > 0)
        {
            _stderr.WriteLine($"Warning: {result.StaleFiles.Count} original source file(s) changed since instrumentation.");
        }

        if (jsonMode)
        {
            WriteJson(new
            {
                succeeded = result.Succeeded,
                exitCode = result.ExitCode,
                workspacePath = result.State.WorkspacePath,
                builtOutputs = result.State.BuiltProjectOutputs,
                staleFiles = result.StaleFiles,
                standardError = result.Succeeded ? null : result.StandardError,
                standardOutput = result.Succeeded ? null : result.StandardOutput
            });
            return result.Succeeded ? ExitCodes.Success : ExitCodes.BuildOrCompilationError;
        }

        if (!result.Succeeded)
        {
            _stderr.WriteLine("Isolated build failed:");
            _stderr.WriteLine(result.StandardOutput);
            _stderr.WriteLine(result.StandardError);
            return ExitCodes.BuildOrCompilationError;
        }

        _stdout.WriteLine($"Isolated build succeeded: {result.State.WorkspacePath}");
        foreach (var kv in result.State.BuiltProjectOutputs)
        {
            _stdout.WriteLine($"  {kv.Key} -> {kv.Value}");
        }
        return ExitCodes.Success;
    }

    private async Task<int> HandleRunAsync(ParsedArgs parsed, bool jsonMode, CancellationToken ct)
    {
        var workspacePath = ResolveWorkspacePath(parsed);
        var state = IsolatedWorkspaceBuilder.LoadWorkspaceState(workspacePath);
        var store = new SessionStore(ProbePaths.GetSessionsRoot());
        var runner = new InstrumentedProcessRunner(store);

        var explicitPipe = parsed.GetOption("--pipe");
        string? pipePrefix = explicitPipe;
        if (string.IsNullOrWhiteSpace(pipePrefix) && parsed.HasFlag("--attach"))
        {
            var resolved = WorkspacePipeInspector.Resolve(null, state.WorkspacePath);
            pipePrefix = resolved.PipePrefix;
            foreach (var warning in resolved.Warnings)
            {
                _stderr.WriteLine($"WARN: {warning}");
            }
        }
        else if (!string.IsNullOrWhiteSpace(explicitPipe))
        {
            var resolved = WorkspacePipeInspector.Resolve(explicitPipe, state.WorkspacePath);
            foreach (var warning in resolved.Warnings)
            {
                _stderr.WriteLine($"WARN: {warning}");
            }
        }

        var result = await runner.RunAsync(
            state,
            projectName: parsed.GetOption("--project"),
            appArgs: parsed.PassThroughArgs,
            scenario: parsed.GetOption("--scenario"),
            bufferCapacity: parsed.GetIntOption("--buffer-capacity", 65536),
            collectorPipePrefix: pipePrefix,
            captureDiagnostics: parsed.HasFlag("--diagnostics"),
            cancellationToken: ct);

        if (jsonMode)
        {
            WriteJson(new
            {
                sessionId = result.Metadata.SessionId,
                exitCode = result.ExitCode,
                status = result.Metadata.Status,
                targetProject = result.Metadata.TargetProject,
                eventsFilePath = result.EventsFilePath,
                standardOutput = result.StandardOutput,
                standardError = result.StandardError
            });
            return result.ExitCode == 0 ? ExitCodes.Success : ExitCodes.RuntimeError;
        }

        _stdout.WriteLine($"Run finished — Session: {result.Metadata.SessionId} (exit code {result.ExitCode})");
        if (!string.IsNullOrWhiteSpace(result.StandardOutput))
        {
            _stdout.WriteLine(result.StandardOutput.TrimEnd());
        }
        if (!string.IsNullOrWhiteSpace(result.StandardError))
        {
            _stderr.WriteLine(result.StandardError.TrimEnd());
        }
        return result.ExitCode == 0 ? ExitCodes.Success : ExitCodes.RuntimeError;
    }

    private async Task<int> HandleCollectAsync(ParsedArgs parsed, bool jsonMode, CancellationToken ct)
    {
        if (parsed.Positionals.Count < 2)
        {
            _stderr.WriteLine("Usage: probe collect <serve|start|stop|pause|resume|clear|mark|status|processes> [options]");
            return ExitCodes.UsageOrValidationError;
        }

        var sub = parsed.Positionals[1].ToLowerInvariant();
        var workspaceOpt = parsed.GetOption("--workspace");
        var resolution = WorkspacePipeInspector.Resolve(parsed.GetOption("--pipe"), workspaceOpt);
        var pipePrefix = resolution.PipePrefix;

        if (sub == "serve")
        {
            var store = new SessionStore(ProbePaths.GetSessionsRoot());
            await using var server = new ProbeCollectorServer(store, pipePrefix);
            var manifestOpt = parsed.GetOption("--manifest");
            if (!string.IsNullOrWhiteSpace(manifestOpt) && File.Exists(manifestOpt))
            {
                server.LoadManifest(manifestOpt);
            }
            else if (resolution.WorkspacePath is { } ws && File.Exists(Path.Combine(ws, "probe-manifest.json")))
            {
                server.LoadManifest(Path.Combine(ws, "probe-manifest.json"));
            }

            server.Start();
            _stderr.WriteLine(
                $"Probe collector listening on pipe '{server.PipePrefix}' (control='{server.ControlPipeName}', runtime='{server.RuntimePipeName}', source='{resolution.PipeSource}').");
            foreach (var warning in resolution.Warnings)
            {
                _stderr.WriteLine($"WARN: {warning}");
            }

            if (!string.IsNullOrWhiteSpace(parsed.GetOption("--session")))
            {
                await server.ExecuteControlRequestAsync(new CollectorControlRequest
                {
                    Command = "start",
                    SessionName = parsed.GetOption("--session"),
                    Scenario = parsed.GetOption("--scenario"),
                    WorkspacePath = resolution.WorkspacePath ?? workspaceOpt,
                    ManifestPath = manifestOpt
                }, ct);
            }

            using var reg = ct.Register(() => { });
            try
            {
                await server.ShutdownRequested.WaitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                // Graceful Ctrl+C shutdown.
            }

            return ExitCodes.Success;
        }

        var client = new ProbeCollectorClient(pipePrefix);

        if (sub == "start")
        {
            if (!await client.IsServerRunningAsync(300, ct))
            {
                SpawnCollectorBackgroundServer(pipePrefix);
                var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
                var ready = false;
                while (DateTime.UtcNow < deadline)
                {
                    if (await client.IsServerRunningAsync(250, ct))
                    {
                        ready = true;
                        break;
                    }
                    await Task.Delay(100, ct);
                }

                if (!ready)
                {
                    var timeoutResp = BuildOfflineResponse(
                        resolution,
                        $"Timed out waiting for collector server on pipe prefix '{pipePrefix}' (control='{resolution.ControlPipe}', runtime='{resolution.RuntimePipe}', source='{resolution.PipeSource}').");
                    return OutputCollectorResponse(timeoutResp, jsonMode);
                }
            }

            var startResp = await SendCollectorRequestAsync(client, new CollectorControlRequest
            {
                Command = "start",
                SessionName = parsed.GetOption("--session") ?? "live",
                Scenario = parsed.GetOption("--scenario"),
                WorkspacePath = resolution.WorkspacePath ?? workspaceOpt,
                ManifestPath = parsed.GetOption("--manifest")
            }, resolution, ct);

            return OutputCollectorResponse(startResp, jsonMode);
        }

        if (sub == "mark")
        {
            var markerName = parsed.GetOption("--name") ?? (parsed.Positionals.Count >= 3 ? parsed.Positionals[2] : null);
            if (string.IsNullOrWhiteSpace(markerName))
            {
                _stderr.WriteLine("Usage: probe collect mark --name <scenario-name> [--phase point|start|end] [--details <text>] [--workspace <dir>] [--pipe <prefix>] [--json]");
                return ExitCodes.UsageOrValidationError;
            }

            var markResp = await SendCollectorRequestAsync(client, new CollectorControlRequest
            {
                Command = "mark",
                MarkerName = markerName,
                MarkerPhase = parsed.GetOption("--phase") ?? "point",
                MarkerDetails = parsed.GetOption("--details")
            }, resolution, ct);

            return OutputCollectorResponse(markResp, jsonMode);
        }

        var request = sub switch
        {
            "stop" => new CollectorControlRequest { Command = "stop", ShutdownServer = parsed.HasFlag("--shutdown") },
            "pause" => new CollectorControlRequest { Command = "pause" },
            "resume" => new CollectorControlRequest { Command = "resume" },
            "clear" => new CollectorControlRequest { Command = "clear" },
            "status" => new CollectorControlRequest { Command = "status" },
            "processes" => new CollectorControlRequest { Command = "processes" },
            "shutdown" => new CollectorControlRequest { Command = "shutdown", ShutdownServer = true },
            _ => null
        };

        if (request is null)
        {
            _stderr.WriteLine($"Unknown collect subcommand '{sub}'.");
            return ExitCodes.UsageOrValidationError;
        }

        var resp = await SendCollectorRequestAsync(client, request, resolution, ct);
        return OutputCollectorResponse(resp, jsonMode);
    }

    private async Task<int> HandleProbesAsync(ParsedArgs parsed, bool jsonMode, CancellationToken ct)
    {
        if (parsed.Positionals.Count < 2)
        {
            _stderr.WriteLine("Usage: probe probes <list|enable|disable|reset> [--id <pat>] [--method <pat>] [--namespace <pat>] [--type <pat>] [--workspace <dir>] [--pipe <prefix>] [--json]");
            return ExitCodes.UsageOrValidationError;
        }

        var sub = parsed.Positionals[1].ToLowerInvariant();
        var resolution = WorkspacePipeInspector.Resolve(parsed.GetOption("--pipe"), parsed.GetOption("--workspace"));
        var client = new ProbeCollectorClient(resolution.PipePrefix);

        var command = sub switch
        {
            "list" => "probes.list",
            "enable" => "probes.enable",
            "disable" => "probes.disable",
            "reset" => "probes.reset",
            _ => null
        };

        if (command is null)
        {
            _stderr.WriteLine($"Unknown probes subcommand '{sub}'. Expected list, enable, disable, or reset.");
            return ExitCodes.UsageOrValidationError;
        }

        var req = new CollectorControlRequest
        {
            Command = command,
            ProbeId = parsed.GetOption("--id") ?? parsed.GetOption("--probe"),
            MethodPattern = parsed.GetOption("--method"),
            TypePattern = parsed.GetOption("--type"),
            NamespacePattern = parsed.GetOption("--namespace"),
            ProjectPattern = parsed.GetOption("--project")
        };

        var resp = await SendCollectorRequestAsync(client, req, resolution, ct);
        return OutputCollectorResponse(resp, jsonMode);
    }

    private static async Task<CollectorControlResponse> SendCollectorRequestAsync(
        ProbeCollectorClient client,
        CollectorControlRequest request,
        CollectorPipeResolution resolution,
        CancellationToken ct)
    {
        try
        {
            var resp = await client.SendAsync(request, ct: ct);
            EnrichCollectorResponse(resp, request.Command, resolution);
            return resp;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException)
        {
            var msg =
                $"No collector is listening on pipe prefix '{resolution.PipePrefix}' " +
                $"(control='{resolution.ControlPipe}', runtime='{resolution.RuntimePipe}', source='{resolution.PipeSource}'). " +
                "Start a collector with 'probe collect start ...' or specify '--workspace <dir>' / '--pipe <prefix>'.";
            return BuildOfflineResponse(resolution, msg);
        }
    }

    private static CollectorControlResponse BuildOfflineResponse(CollectorPipeResolution resolution, string message)
    {
        return new CollectorControlResponse
        {
            Ok = false,
            Message = message,
            Status = new CollectorStatus
            {
                PipePrefix = resolution.PipePrefix,
                ControlPipe = resolution.ControlPipe,
                RuntimePipe = resolution.RuntimePipe,
                PipeSource = resolution.PipeSource,
                State = "offline",
                WorkspacePath = resolution.WorkspacePath,
                WorkspaceConfiguredPipePrefix = resolution.WorkspaceConfiguredPipePrefix,
                WorkspaceConfiguredRuntimePipe = resolution.WorkspaceConfiguredRuntimePipe,
                PipeMismatch = resolution.PipeMismatch
            },
            Warnings = new List<string>(resolution.Warnings)
        };
    }

    private static void EnrichCollectorResponse(
        CollectorControlResponse resp,
        string command,
        CollectorPipeResolution resolution)
    {
        resp.Warnings ??= [];
        var warningsToAdd = new List<string>(resolution.Warnings);
        var configuredPrefix = resolution.WorkspaceConfiguredPipePrefix;
        var configuredRuntimePipe = resolution.WorkspaceConfiguredRuntimePipe;
        var pipeMismatch = resolution.PipeMismatch;

        if (resp.Status is not null)
        {
            resp.Status.PipeSource = resolution.PipeSource;

            // If --workspace wasn't passed on this command, still validate the collector's active session workspace!
            if (string.IsNullOrWhiteSpace(resolution.WorkspacePath) &&
                !string.IsNullOrWhiteSpace(resp.Status.WorkspacePath) &&
                Directory.Exists(resp.Status.WorkspacePath))
            {
                var activeCheck = WorkspacePipeInspector.ValidateAgainstRuntimePipe(
                    resp.Status.WorkspacePath,
                    resp.Status.PipePrefix,
                    resp.Status.RuntimePipe,
                    resolution.PipeSource);

                configuredPrefix = activeCheck.ConfiguredPrefix;
                configuredRuntimePipe = activeCheck.ConfiguredRuntimePipe;
                pipeMismatch = activeCheck.PipeMismatch;
                warningsToAdd.AddRange(activeCheck.Warnings);
            }

            resp.Status.WorkspaceConfiguredPipePrefix = configuredPrefix;
            resp.Status.WorkspaceConfiguredRuntimePipe = configuredRuntimePipe;
            resp.Status.PipeMismatch = pipeMismatch;

            if (string.Equals(command, "status", StringComparison.OrdinalIgnoreCase))
            {
                var s = resp.Status;
                var sessionText = string.IsNullOrWhiteSpace(s.ActiveSessionId) ? "none" : s.ActiveSessionId;
                var workspaceText = string.IsNullOrWhiteSpace(s.WorkspacePath) ? "none" : s.WorkspacePath;
                var mismatchSuffix = s.PipeMismatch
                    ? $" [PIPE MISMATCH: workspace configures '{s.WorkspaceConfiguredRuntimePipe ?? "conflicting profiles"}']"
                    : string.Empty;

                resp.Message =
                    $"Collector [{s.State}] PID={s.CollectorPid}: pipe='{s.PipePrefix}' " +
                    $"(control='{s.ControlPipe}', runtime='{s.RuntimePipe}', source='{s.PipeSource ?? "default"}'), " +
                    $"session='{sessionText}', workspace='{workspaceText}', processes={s.ConnectedProcessCount}, " +
                    $"events={s.TotalEventsReceived}, markers={s.MarkerCount}, probes={s.ManifestProbeCount} (disabled={s.DisabledProbeCount}).{mismatchSuffix}";
            }
            else if (string.Equals(command, "start", StringComparison.OrdinalIgnoreCase) && resp.Ok)
            {
                var s = resp.Status;
                resp.Message =
                    $"Recording started for session '{s.ActiveSessionId}' on pipe '{s.PipePrefix}' " +
                    $"(control='{s.ControlPipe}', runtime='{s.RuntimePipe}', source='{s.PipeSource ?? "default"}').";
            }
        }

        foreach (var w in warningsToAdd)
        {
            if (!resp.Warnings.Contains(w, StringComparer.Ordinal))
            {
                resp.Warnings.Add(w);
            }
        }
    }

    private int OutputCollectorResponse(CollectorControlResponse resp, bool jsonMode)
    {
        if (resp.Warnings is { Count: > 0 })
        {
            foreach (var warning in resp.Warnings)
            {
                _stderr.WriteLine($"WARN: {warning}");
            }
        }

        if (jsonMode)
        {
            WriteJson(resp);
            return resp.Ok ? ExitCodes.Success : ExitCodes.RuntimeError;
        }

        if (!resp.Ok)
        {
            _stderr.WriteLine($"Collector error: {resp.Message}");
            return ExitCodes.RuntimeError;
        }

        if (!string.IsNullOrWhiteSpace(resp.Message))
        {
            _stdout.WriteLine(resp.Message);
        }

        if (resp.Probes is not null)
        {
            if (resp.Probes.Count == 0)
            {
                _stdout.WriteLine("No probes registered in collector manifest.");
            }
            else
            {
                foreach (var p in resp.Probes)
                {
                    var state = p.Enabled ? "ON " : "OFF";
                    _stdout.WriteLine($"  [{state}] {p.ProbeId}  {p.Signature}  ({p.File}:{p.Line})");
                }
            }
        }
        else if (resp.Processes is not null)
        {
            if (resp.Processes.Count == 0)
            {
                _stdout.WriteLine("No connected instrumented processes.");
            }
            else
            {
                foreach (var proc in resp.Processes)
                {
                    var connState = proc.IsConnected ? "connected" : "disconnected";
                    _stdout.WriteLine($"  PID {proc.ProcessId} ({proc.ProcessName}) [{connState}, recording={proc.IsRecording}] events={proc.EventsReceived} dropped={proc.DroppedEvents}");
                }
            }
        }
        else if (resp.Status is not null && string.IsNullOrWhiteSpace(resp.Message))
        {
            var s = resp.Status;
            _stdout.WriteLine(
                $"Collector [{s.State}] PID={s.CollectorPid} pipe={s.PipePrefix} (control={s.ControlPipe}, runtime={s.RuntimePipe}, source={s.PipeSource ?? "default"}) " +
                $"session={s.ActiveSessionId ?? "-"} workspace={s.WorkspacePath ?? "-"} processes={s.ConnectedProcessCount} events={s.TotalEventsReceived} " +
                $"markers={s.MarkerCount} probes={s.ManifestProbeCount} (disabled={s.DisabledProbeCount})");
        }

        return ExitCodes.Success;
    }

    private static void SpawnCollectorBackgroundServer(string pipePrefix)
    {
        var processPath = Environment.ProcessPath;
        var entryAsm = Assembly.GetEntryAssembly()?.Location;

        ProcessStartInfo psi;
        if (!string.IsNullOrWhiteSpace(processPath) &&
            !Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            psi = new ProcessStartInfo(processPath, $"collect serve --pipe \"{pipePrefix}\"");
        }
        else if (!string.IsNullOrWhiteSpace(entryAsm))
        {
            psi = new ProcessStartInfo("dotnet", $"\"{entryAsm}\" collect serve --pipe \"{pipePrefix}\"");
        }
        else
        {
            throw new InvalidOperationException("Cannot locate probe CLI executable to spawn background collector.");
        }

        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardOutput = false;
        psi.RedirectStandardError = false;
        psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        psi.Environment["PROBE_HOME"] = ProbePaths.GetDataRoot();

        Process.Start(psi);
    }

    private int HandlePlaywright(ParsedArgs parsed, bool jsonMode)
    {
        if (parsed.Positionals.Count < 3 || !parsed.Positionals[1].Equals("import", StringComparison.OrdinalIgnoreCase))
        {
            _stderr.WriteLine("Usage: probe playwright import <measurements.json> [--session <id|latest>] [--json]");
            return ExitCodes.UsageOrValidationError;
        }

        var filePath = Path.GetFullPath(parsed.Positionals[2]);
        if (!File.Exists(filePath))
        {
            _stderr.WriteLine($"Playwright measurements file not found: '{filePath}'.");
            return ExitCodes.UsageOrValidationError;
        }

        var text = File.ReadAllText(filePath);
        List<BrowserPaintMeasurement> items;
        if (text.TrimStart().StartsWith('['))
        {
            items = JsonSerializer.Deserialize<List<BrowserPaintMeasurement>>(text, ProbeJson.Pretty) ?? [];
        }
        else
        {
            var single = JsonSerializer.Deserialize<BrowserPaintMeasurement>(text, ProbeJson.Pretty);
            items = single is not null ? [single] : [];
        }

        var store = new SessionStore(ProbePaths.GetSessionsRoot());
        var sessionId = store.ResolveSessionId(parsed.GetOption("--session"));
        var imported = store.ImportPlaywrightMeasurements(sessionId, items);

        if (jsonMode)
        {
            WriteJson(new { sessionId, importedCount = imported });
            return ExitCodes.Success;
        }

        _stdout.WriteLine($"Imported {imported} Playwright measurement(s) into session '{sessionId}'.");
        return ExitCodes.Success;
    }

    private async Task<int> HandleMcpAsync(CancellationToken ct)
    {
        var server = new ProbeMcpServer(Console.In, _stdout, _stderr);
        await server.RunAsync(ct).ConfigureAwait(false);
        return ExitCodes.Success;
    }

    private int HandleSessions(ParsedArgs parsed, bool jsonMode)
    {
        var store = new SessionStore(ProbePaths.GetSessionsRoot());
        var sessions = store.ListSessions();

        if (jsonMode)
        {
            WriteJson(sessions);
            return ExitCodes.Success;
        }

        if (sessions.Count == 0)
        {
            _stdout.WriteLine("No sessions found.");
            return ExitCodes.Success;
        }

        foreach (var s in sessions)
        {
            _stdout.WriteLine($"{s.SessionId}  [{s.Status}]  created={s.CreatedUtc:u}  project={s.TargetProject ?? "-"}  scenario={s.Scenario ?? "-"}");
        }
        return ExitCodes.Success;
    }

    private int HandleAnalyze(ParsedArgs parsed, bool jsonMode)
    {
        var store = new SessionStore(ProbePaths.GetSessionsRoot());
        var data = store.LoadSession(parsed.GetOption("--session"));
        var analyzer = new SessionAnalyzer();
        var report = analyzer.Analyze(
            data.Manifest,
            data.Events,
            data.ProcessStats,
            data.Metadata,
            topHotspots: parsed.GetIntOption("--top", 20),
            maxTreeDepth: parsed.GetIntOption("--depth", 8),
            markers: data.Markers,
            diagnosticsSamples: data.DiagnosticsSamples,
            browserMeasurements: data.BrowserMeasurements);

        if (jsonMode)
        {
            WriteJson(new
            {
                session = report.Session,
                scenario = report.Scenario,
                durationMs = report.DurationMs,
                eventCount = report.EventCount,
                hotspots = report.Hotspots,
                markers = report.Markers,
                distributedTraces = report.DistributedTraces,
                blazorDiagnostics = report.BlazorDiagnostics,
                runtimeDiagnostics = report.RuntimeDiagnostics,
                browserCorrelations = report.BrowserCorrelations,
                quality = report.Quality,
                measurementNote = report.MeasurementNote
            });
            return ExitCodes.Success;
        }

        _stdout.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Session: {report.Session} ({report.DurationMs:F2} ms, {report.EventCount} events, {report.Markers.Count} markers)"));
        _stdout.WriteLine($"Quality: dropped={report.Quality.DroppedEvents}, incomplete={report.Quality.IncompleteSpans}, orphans={report.Quality.OrphanSpans}");
        if (report.DistributedTraces.Count > 0)
        {
            _stdout.WriteLine($"Distributed Traces: {report.DistributedTraces.Count} multi-process trace(s)");
        }
        if (report.BlazorDiagnostics is { Findings.Count: > 0 } blazor)
        {
            _stdout.WriteLine($"Blazor Findings ({blazor.Findings.Count}):");
            foreach (var f in blazor.Findings)
            {
                _stdout.WriteLine($"  [{f.Kind}] {f.Detail}");
            }
        }
        if (report.BrowserCorrelations.Count > 0)
        {
            _stdout.WriteLine($"Browser Correlations ({report.BrowserCorrelations.Count}):");
            foreach (var b in report.BrowserCorrelations)
            {
                var srv = b.ServerSpanEnvelopeMs.HasValue
                    ? string.Create(CultureInfo.InvariantCulture, $"{b.ServerSpanEnvelopeMs.Value:F2}ms")
                    : "unknown";
                var res = b.ResidualMs.HasValue
                    ? string.Create(CultureInfo.InvariantCulture, $"{b.ResidualMs.Value:F2}ms")
                    : "unknown";
                _stdout.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"  [{b.Status}] {b.Scenario}: browser={b.BrowserActionToPaintMs:F2}ms, serverEnvelope={srv}, residual={res} ({b.StatusReason})"));
            }
        }
        _stdout.WriteLine("Top Hotspots:");
        foreach (var h in report.Hotspots)
        {
            _stdout.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"  {h.DurationMs,8:F2}ms (unexplained={h.UnexplainedElapsedMs:F2}ms, calls={h.Calls})  {h.Symbol}  [{h.File}:{h.Line}]"));
        }
        return ExitCodes.Success;
    }

    private int HandleTree(ParsedArgs parsed, bool jsonMode)
    {
        var store = new SessionStore(ProbePaths.GetSessionsRoot());
        var data = store.LoadSession(parsed.GetOption("--session"));
        var depth = parsed.GetIntOption("--depth", 8);
        var analyzer = new SessionAnalyzer();
        var report = analyzer.Analyze(data.Manifest, data.Events, data.ProcessStats, data.Metadata, maxTreeDepth: depth, markers: data.Markers);

        if (jsonMode)
        {
            WriteJson(new { session = report.Session, depth, callTree = report.CallTree, markers = report.Markers, quality = report.Quality });
            return ExitCodes.Success;
        }

        var sb = new StringBuilder();
        foreach (var root in report.CallTree)
        {
            MarkdownReportExporter.AppendTreeNode(sb, root, 0);
        }
        _stdout.Write(sb.ToString());
        return ExitCodes.Success;
    }

    private int HandleHotspots(ParsedArgs parsed, bool jsonMode)
    {
        var store = new SessionStore(ProbePaths.GetSessionsRoot());
        var data = store.LoadSession(parsed.GetOption("--session"));
        var top = parsed.GetIntOption("--top", 20);
        var analyzer = new SessionAnalyzer();
        var report = analyzer.Analyze(data.Manifest, data.Events, data.ProcessStats, data.Metadata, topHotspots: top, markers: data.Markers);

        if (jsonMode)
        {
            WriteJson(new { session = report.Session, hotspots = report.Hotspots, quality = report.Quality });
            return ExitCodes.Success;
        }

        foreach (var h in report.Hotspots)
        {
            _stdout.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{h.DurationMs,9:F2}ms  unexplained={h.UnexplainedElapsedMs,8:F2}ms  calls={h.Calls,4}  {h.Symbol} ({h.File}:{h.Line})"));
        }
        return ExitCodes.Success;
    }

    private int HandleTimeline(ParsedArgs parsed, bool jsonMode)
    {
        var store = new SessionStore(ProbePaths.GetSessionsRoot());
        var data = store.LoadSession(parsed.GetOption("--session"));
        var limit = parsed.GetIntOption("--limit", 200);
        var timeline = TimelineAndComparisonEngine.BuildTimeline(
            data.Manifest,
            data.Events,
            data.ProcessStats,
            data.Markers,
            data.Metadata,
            limit);

        if (jsonMode)
        {
            WriteJson(timeline);
            return ExitCodes.Success;
        }

        _stdout.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Timeline — Session: {timeline.Session} ({timeline.TotalDurationMs:F2} ms, {timeline.EntryCount} entries)"));
        foreach (var e in timeline.Entries)
        {
            if (e.Kind == "marker")
            {
                _stdout.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"  +{e.StartOffsetMs,8:F2}ms  [MARKER:{e.MarkerPhase}] {e.MarkerName} ({e.MarkerId})"));
            }
            else
            {
                _stdout.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"  +{e.StartOffsetMs,8:F2}ms  pid={e.ProcessId} tid={e.ThreadId} dur={e.DurationMs:F2}ms excl={e.ExclusiveElapsedMs:F2}ms  {e.Symbol}"));
            }
        }
        return ExitCodes.Success;
    }

    private int HandleCompare(ParsedArgs parsed, bool jsonMode)
    {
        var baselineId = parsed.GetOption("--baseline");
        var currentId = parsed.GetOption("--current");
        if (string.IsNullOrWhiteSpace(baselineId) || string.IsNullOrWhiteSpace(currentId))
        {
            _stderr.WriteLine("Usage: probe compare --baseline <session-1> --current <session-2> [--json]");
            return ExitCodes.UsageOrValidationError;
        }

        var store = new SessionStore(ProbePaths.GetSessionsRoot());
        var baseData = store.LoadSession(baselineId);
        var currData = store.LoadSession(currentId);
        var analyzer = new SessionAnalyzer();

        var baseReport = analyzer.Analyze(baseData.Manifest, baseData.Events, baseData.ProcessStats, baseData.Metadata, topHotspots: int.MaxValue, markers: baseData.Markers);
        var currReport = analyzer.Analyze(currData.Manifest, currData.Events, currData.ProcessStats, currData.Metadata, topHotspots: int.MaxValue, markers: currData.Markers);
        var comparison = TimelineAndComparisonEngine.Compare(baseReport, currReport);

        if (jsonMode)
        {
            WriteJson(comparison);
            return ExitCodes.Success;
        }

        var pctStr = comparison.DurationDeltaPercent.HasValue
            ? string.Create(CultureInfo.InvariantCulture, $" ({comparison.DurationDeltaPercent.Value:+0.0;-0.0;0.0}%)")
            : string.Empty;
        _stdout.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"Compare: {comparison.BaselineSession} ({comparison.BaselineDurationMs:F2}ms) -> {comparison.CurrentSession} ({comparison.CurrentDurationMs:F2}ms) delta={comparison.DurationDeltaMs:+0.00;-0.00;0.00}ms{pctStr}"));
        _stdout.WriteLine($"Summary: improved={comparison.ImprovedCount}, regressed={comparison.RegressedCount}, unchanged={comparison.UnchangedCount}, added={comparison.AddedCount}, removed={comparison.RemovedCount}");
        foreach (var s in comparison.Symbols)
        {
            var sPct = s.TotalDeltaPercent.HasValue
                ? string.Create(CultureInfo.InvariantCulture, $" ({s.TotalDeltaPercent.Value:+0.0;-0.0;0.0}%)")
                : string.Empty;
            _stdout.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"  [{s.Classification,-9}] {s.Symbol}: {s.BaselineTotalMs:F2}ms ({s.BaselineCalls}x) -> {s.CurrentTotalMs:F2}ms ({s.CurrentCalls}x) delta={s.TotalDeltaMs:+0.00;-0.00;0.00}ms{sPct}"));
        }
        return ExitCodes.Success;
    }

    private int HandleQuery(ParsedArgs parsed, bool jsonMode)
    {
        var store = new SessionStore(ProbePaths.GetSessionsRoot());
        var data = store.LoadSession(parsed.GetOption("--session"));
        var filter = new QueryFilter
        {
            MethodPattern = parsed.GetOption("--method"),
            TypePattern = parsed.GetOption("--type"),
            NamespacePattern = parsed.GetOption("--namespace"),
            ProbeId = parsed.GetOption("--probe"),
            MinDurationMs = parsed.GetDoubleOption("--min-ms")
        };

        var analyzer = new SessionAnalyzer();
        var result = analyzer.Query(data.Manifest, data.Events, data.ProcessStats, filter, data.Metadata);

        if (jsonMode)
        {
            WriteJson(result);
            return ExitCodes.Success;
        }

        _stdout.WriteLine($"Query matched {result.MatchedEventCount} invocation(s) across {result.MatchedSymbols.Count} symbol(s):");
        foreach (var s in result.MatchedSymbols)
        {
            _stdout.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"  {s.Symbol}: calls={s.Calls}, total={s.TotalElapsedMs:F2}ms, excl={s.TotalExclusiveMs:F2}ms, p95={s.P95Ms:F2}ms ({s.File}:{s.Line})"));
        }
        return ExitCodes.Success;
    }

    private int HandleExport(ParsedArgs parsed)
    {
        var store = new SessionStore(ProbePaths.GetSessionsRoot());
        var data = store.LoadSession(parsed.GetOption("--session"));
        var format = (parsed.GetOption("--format") ?? "markdown").ToLowerInvariant();
        var analyzer = new SessionAnalyzer();
        var report = analyzer.Analyze(
            data.Manifest,
            data.Events,
            data.ProcessStats,
            data.Metadata,
            markers: data.Markers,
            diagnosticsSamples: data.DiagnosticsSamples,
            browserMeasurements: data.BrowserMeasurements);

        string content = format switch
        {
            "markdown" or "md" => MarkdownReportExporter.Export(report),
            "json" => JsonSerializer.Serialize(report, ProbeJson.Pretty),
            _ => throw new InvalidOperationException($"Unsupported export format '{format}'. Expected 'markdown' or 'json'.")
        };

        var outputPath = parsed.GetOption("--output");
        if (!string.IsNullOrWhiteSpace(outputPath))
        {
            File.WriteAllText(outputPath, content);
            _stderr.WriteLine($"Exported {format} report to '{outputPath}'.");
        }
        else
        {
            _stdout.Write(content);
        }

        return ExitCodes.Success;
    }

    private int HandleClean(ParsedArgs parsed, bool jsonMode)
    {
        var policy = WorkspacePathPolicy.Default;
        var wsRoot = ProbePaths.GetWorkspacesRoot();
        var sessionsRoot = ProbePaths.GetSessionsRoot();
        var protectedRoots = new[] { ProbePaths.GetDataRoot(), wsRoot, sessionsRoot };

        var specificWorkspace = parsed.GetOption("--workspace");
        var specificSession = parsed.GetOption("--session");
        var cleanAll = parsed.HasFlag("--all");
        var cleanAllWorkspaces = parsed.HasFlag("--all-workspaces") || cleanAll;
        var cleanSessions = parsed.HasFlag("--sessions") || cleanAll;

        var hasExplicitTarget = !string.IsNullOrWhiteSpace(specificWorkspace) ||
                                !string.IsNullOrWhiteSpace(specificSession) ||
                                cleanAllWorkspaces ||
                                cleanSessions;

        // Bare `probe clean` deletes NOTHING — prints a safe preview of owned directories and usage guidance.
        if (!hasExplicitTarget)
        {
            var ownedWorkspaces = new List<string>();
            var unownedWorkspaces = new List<string>();
            if (Directory.Exists(wsRoot))
            {
                foreach (var dir in Directory.EnumerateDirectories(wsRoot))
                {
                    if (policy.ValidateForWorkspaceDeletion(dir, protectedRoots).IsAllowed)
                        ownedWorkspaces.Add(dir);
                    else
                        unownedWorkspaces.Add(dir);
                }
            }

            var ownedSessions = new List<string>();
            if (Directory.Exists(sessionsRoot))
            {
                foreach (var dir in Directory.EnumerateDirectories(sessionsRoot))
                {
                    if (policy.ValidateForSessionDeletion(dir, protectedRoots).IsAllowed)
                        ownedSessions.Add(dir);
                }
            }

            if (jsonMode)
            {
                WriteJson(new
                {
                    previewOnly = true,
                    removedWorkspaces = 0,
                    removedSessions = 0,
                    ownedWorkspaces,
                    unownedSkipped = unownedWorkspaces,
                    ownedSessions,
                    hint = "Specify --workspace <dir>, --session <id>, --all-workspaces, --sessions, or --all to delete."
                });
                return ExitCodes.Success;
            }

            _stdout.WriteLine("Preview only — no files were deleted.");
            _stdout.WriteLine($"  Owned workspaces ({ownedWorkspaces.Count}), unowned skipped ({unownedWorkspaces.Count}), owned sessions ({ownedSessions.Count}).");
            _stdout.WriteLine("  Use --workspace <dir>, --session <id>, --all-workspaces, --sessions, or --all to delete.");
            return ExitCodes.Success;
        }

        var removedWorkspaces = 0;
        var removedSessions = 0;
        var skippedUnowned = new List<string>();

        if (!string.IsNullOrWhiteSpace(specificWorkspace))
        {
            var check = policy.ValidateForWorkspaceDeletion(specificWorkspace, protectedRoots);
            if (!check.IsAllowed)
            {
                throw new WorkspaceSafetyException(check.ReasonCode!, check.Reason!);
            }

            Directory.Delete(policy.NormalizePath(specificWorkspace), recursive: true);
            removedWorkspaces++;
        }
        else if (!string.IsNullOrWhiteSpace(specificSession))
        {
            var idCheck = policy.ValidateSessionIdentifier(specificSession);
            if (!idCheck.IsAllowed)
            {
                throw new WorkspaceSafetyException(idCheck.ReasonCode!, idCheck.Reason!);
            }

            var ws = Path.Combine(wsRoot, specificSession);
            var check = policy.ValidateForWorkspaceDeletion(ws, protectedRoots);
            if (!check.IsAllowed)
            {
                throw new WorkspaceSafetyException(check.ReasonCode!, check.Reason!);
            }

            Directory.Delete(policy.NormalizePath(ws), recursive: true);
            removedWorkspaces++;
        }
        else if (cleanAllWorkspaces)
        {
            if (Directory.Exists(wsRoot))
            {
                foreach (var dir in Directory.EnumerateDirectories(wsRoot))
                {
                    var check = policy.ValidateForWorkspaceDeletion(dir, protectedRoots);
                    if (!check.IsAllowed)
                    {
                        skippedUnowned.Add(dir);
                        _stderr.WriteLine($"Skipped unowned directory '{dir}': {check.Reason}");
                        continue;
                    }

                    Directory.Delete(policy.NormalizePath(dir), recursive: true);
                    removedWorkspaces++;
                }
            }
        }

        if (cleanSessions)
        {
            var store = new SessionStore(sessionsRoot);
            var (removed, skippedSess) = store.CleanOwnedSessions(protectedRoots);
            removedSessions = removed;
            skippedUnowned.AddRange(skippedSess);
        }

        if (jsonMode)
        {
            WriteJson(new { removedWorkspaces, removedSessions, skippedUnowned });
            return ExitCodes.Success;
        }

        _stdout.WriteLine($"Cleaned {removedWorkspaces} workspace(s) and {removedSessions} session(s) (skipped {skippedUnowned.Count} unowned).");
        return ExitCodes.Success;
    }

    private static string ResolveWorkspacePath(ParsedArgs parsed)
    {
        var explicitWs = parsed.GetOption("--workspace");
        if (!string.IsNullOrWhiteSpace(explicitWs))
        {
            return Path.GetFullPath(explicitWs);
        }

        var session = parsed.GetOption("--session");
        var wsRoot = ProbePaths.GetWorkspacesRoot();
        if (!string.IsNullOrWhiteSpace(session))
        {
            return Path.Combine(wsRoot, session);
        }

        if (Directory.Exists(wsRoot))
        {
            var latest = Directory.EnumerateDirectories(wsRoot)
                .OrderByDescending(d => Directory.GetLastWriteTimeUtc(d))
                .FirstOrDefault();
            if (latest is not null)
            {
                return latest;
            }
        }

        throw new InvalidOperationException("No instrumented workspace found. Run 'probe instrument <plan.json>' first or specify --workspace.");
    }

    private int UnknownCommand(string command)
    {
        _stderr.WriteLine($"Unknown command '{command}'. Run 'probe --help' for usage.");
        return ExitCodes.UsageOrValidationError;
    }

    private void WriteJson(object value)
    {
        _stdout.WriteLine(JsonSerializer.Serialize(value, ProbeJson.Pretty));
    }

    private void PrintHelp()
    {
        _stdout.WriteLine("""
            Probe.NET — Agent-driven .NET runtime instrumentation toolkit (Phase 4)

            Usage:
              probe inspect <solution-or-project> [--project <filter>] [--json]
              probe symbols --project <path-or-name> [--solution <path>] [--json]
              probe plan validate <plan.json> [--json]
              probe plan preview <plan.json> [--json]
              probe instrument <plan.json> [--workspace <dir>] [--vs-profile] [--pipe <prefix>] [--json]
              probe prepare-vs [--workspace <dir>] [--session <id>] [--pipe <prefix>] [--json]
              probe build [--workspace <dir>] [--session <id>] [--no-restore] [--json]
              probe run [--workspace <dir>] [--session <id>] [--project <name>] [--scenario <label>] [--pipe <prefix>|--attach] [--diagnostics] [--json] [-- <args...>]
              probe playwright import <measurements.json> [--session <id|latest>] [--json]
              probe mcp

              probe collect serve [--workspace <dir>] [--pipe <prefix>] [--manifest <path>] [--session <name>]
              probe collect start [--session <name>] [--scenario <label>] [--workspace <dir>] [--manifest <path>] [--pipe <prefix>] [--json]
              probe collect stop [--workspace <dir>] [--pipe <prefix>] [--shutdown] [--json]
              probe collect pause [--workspace <dir>] [--pipe <prefix>] [--json]
              probe collect resume [--workspace <dir>] [--pipe <prefix>] [--json]
              probe collect clear [--workspace <dir>] [--pipe <prefix>] [--json]
              probe collect mark --name <label> [--phase point|start|end] [--details <text>] [--workspace <dir>] [--pipe <prefix>] [--json]
              probe collect status [--workspace <dir>] [--pipe <prefix>] [--json]
              probe collect processes [--workspace <dir>] [--pipe <prefix>] [--json]

              probe probes list [--id <pat>] [--method <pat>] [--namespace <pat>] [--type <pat>] [--workspace <dir>] [--pipe <prefix>] [--json]
              probe probes enable [--id <pat>] [--method <pat>] [--namespace <pat>] [--type <pat>] [--workspace <dir>] [--pipe <prefix>] [--json]
              probe probes disable [--id <pat>] [--method <pat>] [--namespace <pat>] [--type <pat>] [--workspace <dir>] [--pipe <prefix>] [--json]
              probe probes reset [--workspace <dir>] [--pipe <prefix>] [--json]

              probe sessions list [--json]
              probe analyze [--session <id|latest>] [--top <n>] [--depth <n>] [--json]
              probe tree [--session <id|latest>] [--depth <n>] [--json]
              probe hotspots [--session <id|latest>] [--top <n>] [--json]
              probe timeline [--session <id|latest>] [--limit <n>] [--json]
              probe compare --baseline <s1> --current <s2> [--json]
              probe query [--session <id|latest>] [--method <pat>] [--type <pat>] [--namespace <pat>] [--probe <id>] [--min-ms <n>] [--json]
              probe export [--session <id|latest>] [--format markdown|json] [--output <path>]
              probe clean [--workspace <dir>] [--session <id>] [--all-workspaces] [--sessions] [--all] [--json] (bare clean previews only)
            """);
    }
}
