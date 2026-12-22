using System.Globalization;
using System.Text;
using System.Text.Json;
using Probe.Analysis;
using Probe.Build;
using Probe.Collector;
using Probe.Core.Json;
using Probe.Core.Planning;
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
            _stdout.WriteLine("probe 0.1.0-phase1");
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
                "build" => await HandleBuildAsync(parsed, jsonMode, cancellationToken),
                "run" => await HandleRunAsync(parsed, jsonMode, cancellationToken),
                "sessions" => HandleSessions(parsed, jsonMode),
                "analyze" => HandleAnalyze(parsed, jsonMode),
                "tree" => HandleTree(parsed, jsonMode),
                "hotspots" => HandleHotspots(parsed, jsonMode),
                "query" => HandleQuery(parsed, jsonMode),
                "export" => HandleExport(parsed),
                "clean" => HandleClean(parsed, jsonMode),
                _ => UnknownCommand(command)
            };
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
                warnings = result.Warnings
            });
            return ExitCodes.Success;
        }

        _stdout.WriteLine($"Instrumented workspace created: {result.State.WorkspacePath}");
        _stdout.WriteLine($"  Session: {result.State.Session}");
        _stdout.WriteLine($"  Probes inserted: {result.Manifest.Probes.Count}");
        _stdout.WriteLine($"  Skipped targets: {result.Manifest.Skipped.Count}");
        foreach (var w in result.Warnings)
        {
            _stderr.WriteLine($"  WARN: {w}");
        }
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

        var result = await runner.RunAsync(
            state,
            projectName: parsed.GetOption("--project"),
            appArgs: parsed.PassThroughArgs,
            scenario: parsed.GetOption("--scenario"),
            bufferCapacity: parsed.GetIntOption("--buffer-capacity", 65536),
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
            maxTreeDepth: parsed.GetIntOption("--depth", 8));

        if (jsonMode)
        {
            WriteJson(new
            {
                session = report.Session,
                scenario = report.Scenario,
                durationMs = report.DurationMs,
                eventCount = report.EventCount,
                hotspots = report.Hotspots,
                quality = report.Quality,
                measurementNote = report.MeasurementNote
            });
            return ExitCodes.Success;
        }

        _stdout.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Session: {report.Session} ({report.DurationMs:F2} ms, {report.EventCount} events)"));
        _stdout.WriteLine($"Quality: dropped={report.Quality.DroppedEvents}, incomplete={report.Quality.IncompleteSpans}, orphans={report.Quality.OrphanSpans}");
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
        var report = analyzer.Analyze(data.Manifest, data.Events, data.ProcessStats, data.Metadata, maxTreeDepth: depth);

        if (jsonMode)
        {
            WriteJson(new { session = report.Session, depth, callTree = report.CallTree, quality = report.Quality });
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
        var report = analyzer.Analyze(data.Manifest, data.Events, data.ProcessStats, data.Metadata, topHotspots: top);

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
        var report = analyzer.Analyze(data.Manifest, data.Events, data.ProcessStats, data.Metadata);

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
        var removedWorkspaces = 0;
        var removedSessions = 0;

        var specificWorkspace = parsed.GetOption("--workspace");
        var specificSession = parsed.GetOption("--session");
        var cleanAll = parsed.HasFlag("--all");
        var cleanSessions = parsed.HasFlag("--sessions") || cleanAll;

        if (!string.IsNullOrWhiteSpace(specificWorkspace))
        {
            if (Directory.Exists(specificWorkspace))
            {
                Directory.Delete(specificWorkspace, recursive: true);
                removedWorkspaces++;
            }
        }
        else if (!string.IsNullOrWhiteSpace(specificSession))
        {
            var ws = Path.Combine(ProbePaths.GetWorkspacesRoot(), specificSession);
            if (Directory.Exists(ws))
            {
                Directory.Delete(ws, recursive: true);
                removedWorkspaces++;
            }
        }
        else
        {
            var wsRoot = ProbePaths.GetWorkspacesRoot();
            if (Directory.Exists(wsRoot))
            {
                foreach (var dir in Directory.EnumerateDirectories(wsRoot))
                {
                    Directory.Delete(dir, recursive: true);
                    removedWorkspaces++;
                }
            }
        }

        if (cleanSessions)
        {
            var store = new SessionStore(ProbePaths.GetSessionsRoot());
            removedSessions = store.CleanAllSessions();
        }

        if (jsonMode)
        {
            WriteJson(new { removedWorkspaces, removedSessions });
            return ExitCodes.Success;
        }

        _stdout.WriteLine($"Cleaned {removedWorkspaces} workspace(s) and {removedSessions} session(s).");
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
            Probe.NET — Agent-driven .NET runtime instrumentation toolkit (Phase 1)

            Usage:
              probe inspect <solution-or-project> [--project <filter>] [--json]
              probe symbols --project <path-or-name> [--solution <path>] [--json]
              probe plan validate <plan.json> [--json]
              probe plan preview <plan.json> [--json]
              probe instrument <plan.json> [--workspace <dir>] [--json]
              probe build [--workspace <dir>] [--session <id>] [--no-restore] [--json]
              probe run [--workspace <dir>] [--session <id>] [--project <name>] [--scenario <label>] [--json] [-- <args...>]
              probe sessions list [--json]
              probe analyze [--session <id|latest>] [--top <n>] [--depth <n>] [--json]
              probe tree [--session <id|latest>] [--depth <n>] [--json]
              probe hotspots [--session <id|latest>] [--top <n>] [--json]
              probe query [--session <id|latest>] [--method <pat>] [--type <pat>] [--namespace <pat>] [--probe <id>] [--min-ms <n>] [--json]
              probe export [--session <id|latest>] [--format markdown|json] [--output <path>]
              probe clean [--workspace <dir>] [--session <id>] [--sessions] [--all] [--json]
            """);
    }
}
