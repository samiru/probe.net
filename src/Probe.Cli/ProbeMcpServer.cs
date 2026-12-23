using System.Text.Json;
using Probe.Core.Json;

namespace Probe.Cli;

/// <summary>
/// Standards-compliant stdio JSON-RPC 2.0 Model Context Protocol (MCP) server exposing
/// Probe.NET's deterministic inspection, planning, instrumentation, collection, and analysis
/// capabilities directly to AI coding agents.
/// </summary>
public sealed class ProbeMcpServer
{
    private readonly TextReader _input;
    private readonly TextWriter _output;
    private readonly TextWriter _stderr;

    public ProbeMcpServer(TextReader? input = null, TextWriter? output = null, TextWriter? stderr = null)
    {
        _input = input ?? Console.In;
        _output = output ?? Console.Out;
        _stderr = stderr ?? Console.Error;
    }

    public async Task RunAsync(CancellationToken ct = default)
    {
        while (!ct.IsCancellationRequested)
        {
            var line = await _input.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null)
            {
                break;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            try
            {
                var response = await HandleMessageAsync(line, ct).ConfigureAwait(false);
                if (response is not null)
                {
                    await _output.WriteLineAsync(response).ConfigureAwait(false);
                    await _output.FlushAsync().ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                _stderr.WriteLine($"MCP error: {ex.Message}");
            }
        }
    }

    public async Task<string?> HandleMessageAsync(string jsonLine, CancellationToken ct = default)
    {
        using var doc = JsonDocument.Parse(jsonLine);
        var root = doc.RootElement;
        var hasId = root.TryGetProperty("id", out var idElem);
        var method = root.TryGetProperty("method", out var methodElem) ? methodElem.GetString() : null;

        if (string.IsNullOrWhiteSpace(method))
        {
            return hasId ? BuildErrorResponse(idElem, -32600, "Invalid Request: missing 'method'.") : null;
        }

        // Notifications have no id and expect no response
        if (method.StartsWith("notifications/", StringComparison.Ordinal))
        {
            return null;
        }

        object? result = method switch
        {
            "initialize" => new
            {
                protocolVersion = "2024-11-05",
                capabilities = new { tools = new { listChanged = false } },
                serverInfo = new { name = "probe-net", version = "0.5.0" }
            },
            "ping" => new { },
            "tools/list" => new { tools = GetToolDefinitions() },
            "tools/call" => await ExecuteToolCallAsync(root, ct).ConfigureAwait(false),
            _ => null
        };

        if (result is null)
        {
            return hasId ? BuildErrorResponse(idElem, -32601, $"Method not found: '{method}'.") : null;
        }

        return hasId ? BuildSuccessResponse(idElem, result) : null;
    }

    private async Task<object> ExecuteToolCallAsync(JsonElement root, CancellationToken ct)
    {
        if (!root.TryGetProperty("params", out var p) || !p.TryGetProperty("name", out var nameElem))
        {
            return BuildToolResult("Missing 'params.name'.", isError: true);
        }

        var toolName = nameElem.GetString() ?? string.Empty;
        var argsObj = p.TryGetProperty("arguments", out var a) && a.ValueKind == JsonValueKind.Object ? a : default;

        var cliArgs = MapToolCallToCliArgs(toolName, argsObj);
        if (cliArgs is null)
        {
            return BuildToolResult($"Unknown MCP tool '{toolName}'.", isError: true);
        }

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var app = new ProbeCliApp(stdout, stderr);
        var exitCode = await app.RunAsync(cliArgs.ToArray(), ct).ConfigureAwait(false);

        var outText = stdout.ToString().Trim();
        var errText = stderr.ToString().Trim();
        var combined = string.IsNullOrEmpty(outText) ? errText : outText;

        return BuildToolResult(combined, isError: exitCode != ExitCodes.Success);
    }

    private static List<string>? MapToolCallToCliArgs(string toolName, JsonElement args)
    {
        string? GetStr(string name) =>
            args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString()
                : null;
        int? GetInt(string name) =>
            args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
                ? v.GetInt32()
                : null;
        bool GetBool(string name) =>
            args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

        var list = new List<string>();
        switch (toolName)
        {
            case "probe_inspect":
                list.Add("inspect");
                if (GetStr("path") is { } path) list.Add(path);
                if (GetStr("project") is { } proj) { list.Add("--project"); list.Add(proj); }
                list.Add("--json");
                return list;

            case "probe_plan_validate":
                list.AddRange(["plan", "validate", GetStr("planPath") ?? string.Empty, "--json"]);
                return list;

            case "probe_plan_preview":
                list.AddRange(["plan", "preview", GetStr("planPath") ?? string.Empty, "--json"]);
                return list;

            case "probe_instrument":
                list.AddRange(["instrument", GetStr("planPath") ?? string.Empty]);
                if (GetStr("workspace") is { } ws) { list.Add("--workspace"); list.Add(ws); }
                if (GetBool("vsProfile")) list.Add("--vs-profile");
                if (GetStr("pipe") is { } pipe) { list.Add("--pipe"); list.Add(pipe); }
                list.Add("--json");
                return list;

            case "probe_build":
                list.Add("build");
                if (GetStr("workspace") is { } bws) { list.Add("--workspace"); list.Add(bws); }
                list.Add("--json");
                return list;

            case "probe_run":
                list.Add("run");
                if (GetStr("workspace") is { } rws) { list.Add("--workspace"); list.Add(rws); }
                if (GetStr("project") is { } rproj) { list.Add("--project"); list.Add(rproj); }
                if (GetStr("scenario") is { } scen) { list.Add("--scenario"); list.Add(scen); }
                if (GetStr("pipe") is { } rpipe) { list.Add("--pipe"); list.Add(rpipe); }
                if (GetBool("diagnostics")) list.Add("--diagnostics");
                list.Add("--json");
                return list;

            case "probe_analyze":
                list.Add("analyze");
                if (GetStr("session") is { } asess) { list.Add("--session"); list.Add(asess); }
                if (GetInt("top") is { } atop) { list.Add("--top"); list.Add(atop.ToString()); }
                if (GetInt("depth") is { } adepth) { list.Add("--depth"); list.Add(adepth.ToString()); }
                list.Add("--json");
                return list;

            case "probe_tree":
                list.Add("tree");
                if (GetStr("session") is { } tsess) { list.Add("--session"); list.Add(tsess); }
                if (GetInt("depth") is { } tdepth) { list.Add("--depth"); list.Add(tdepth.ToString()); }
                list.Add("--json");
                return list;

            case "probe_hotspots":
                list.Add("hotspots");
                if (GetStr("session") is { } hsess) { list.Add("--session"); list.Add(hsess); }
                if (GetInt("top") is { } htop) { list.Add("--top"); list.Add(htop.ToString()); }
                list.Add("--json");
                return list;

            case "probe_timeline":
                list.Add("timeline");
                if (GetStr("session") is { } tlsess) { list.Add("--session"); list.Add(tlsess); }
                if (GetInt("limit") is { } tllim) { list.Add("--limit"); list.Add(tllim.ToString()); }
                list.Add("--json");
                return list;

            case "probe_compare":
                list.AddRange(["compare", "--baseline", GetStr("baseline") ?? string.Empty, "--current", GetStr("current") ?? string.Empty, "--json"]);
                return list;

            case "probe_query":
                list.Add("query");
                if (GetStr("session") is { } qsess) { list.Add("--session"); list.Add(qsess); }
                if (GetStr("method") is { } qm) { list.Add("--method"); list.Add(qm); }
                if (GetStr("type") is { } qt) { list.Add("--type"); list.Add(qt); }
                if (GetStr("namespace") is { } qns) { list.Add("--namespace"); list.Add(qns); }
                list.Add("--json");
                return list;

            case "probe_collect_control":
                list.Add("collect");
                list.Add(GetStr("action") ?? "status");
                if (GetStr("session") is { } csess) { list.Add("--session"); list.Add(csess); }
                if (GetStr("scenario") is { } cscen) { list.Add("--scenario"); list.Add(cscen); }
                if (GetStr("workspace") is { } cws) { list.Add("--workspace"); list.Add(cws); }
                if (GetStr("manifest") is { } cman) { list.Add("--manifest"); list.Add(cman); }
                if (GetStr("pipe") is { } cpipe) { list.Add("--pipe"); list.Add(cpipe); }
                if (GetStr("name") is { } cname) { list.Add("--name"); list.Add(cname); }
                if (GetBool("shutdown")) list.Add("--shutdown");
                list.Add("--json");
                return list;

            case "probe_probes_control":
                list.Add("probes");
                list.Add(GetStr("action") ?? "list");
                if (GetStr("id") is { } pid) { list.Add("--id"); list.Add(pid); }
                if (GetStr("method") is { } pm) { list.Add("--method"); list.Add(pm); }
                if (GetStr("type") is { } pt) { list.Add("--type"); list.Add(pt); }
                if (GetStr("namespace") is { } pns) { list.Add("--namespace"); list.Add(pns); }
                if (GetStr("project") is { } pproj) { list.Add("--project"); list.Add(pproj); }
                if (GetStr("workspace") is { } pws) { list.Add("--workspace"); list.Add(pws); }
                if (GetStr("pipe") is { } ppipe) { list.Add("--pipe"); list.Add(ppipe); }
                list.Add("--json");
                return list;

            default:
                return null;
        }
    }

    private static object BuildToolResult(string text, bool isError) => new
    {
        content = new[] { new { type = "text", text } },
        isError
    };

    private static string BuildSuccessResponse(JsonElement id, object result)
    {
        var payload = new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["id"] = JsonSerializer.Deserialize<object>(id.GetRawText()),
            ["result"] = result
        };
        return JsonSerializer.Serialize(payload, ProbeJson.Compact);
    }

    private static string BuildErrorResponse(JsonElement id, int code, string message)
    {
        var payload = new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["id"] = JsonSerializer.Deserialize<object>(id.GetRawText()),
            ["error"] = new { code, message }
        };
        return JsonSerializer.Serialize(payload, ProbeJson.Compact);
    }

    private static object[] GetToolDefinitions() =>
    [
        ToolDef("probe_inspect", "Inspect a .NET solution or project and list instrumentable methods.", new { type = "object", required = new[] { "path" }, properties = new { path = new { type = "string" }, project = new { type = "string" } } }),
        ToolDef("probe_plan_validate", "Validate a JSON instrumentation plan.", new { type = "object", required = new[] { "planPath" }, properties = new { planPath = new { type = "string" } } }),
        ToolDef("probe_plan_preview", "Preview matched probes and skipped constructs without writing files.", new { type = "object", required = new[] { "planPath" }, properties = new { planPath = new { type = "string" } } }),
        ToolDef("probe_instrument", "Create an isolated instrumented workspace from a plan.", new { type = "object", required = new[] { "planPath" }, properties = new { planPath = new { type = "string" }, workspace = new { type = "string" }, vsProfile = new { type = "boolean" }, pipe = new { type = "string" } } }),
        ToolDef("probe_build", "Build an isolated instrumented workspace with portable PDBs.", new { type = "object", properties = new { workspace = new { type = "string" } } }),
        ToolDef("probe_run", "Execute an instrumented workspace and record telemetry.", new { type = "object", properties = new { workspace = new { type = "string" }, project = new { type = "string" }, scenario = new { type = "string" }, pipe = new { type = "string" }, diagnostics = new { type = "boolean" } } }),
        ToolDef("probe_analyze", "Analyze a recorded session (hotspots, unexplained elapsed, Blazor/distributed/runtime diagnostics).", new { type = "object", properties = new { session = new { type = "string" }, top = new { type = "integer" }, depth = new { type = "integer" } } }),
        ToolDef("probe_tree", "Retrieve a depth-bounded execution call tree.", new { type = "object", properties = new { session = new { type = "string" }, depth = new { type = "integer" } } }),
        ToolDef("probe_hotspots", "Retrieve top performance hotspots.", new { type = "object", properties = new { session = new { type = "string" }, top = new { type = "integer" } } }),
        ToolDef("probe_timeline", "Retrieve chronological timeline of spans and scenario markers.", new { type = "object", properties = new { session = new { type = "string" }, limit = new { type = "integer" } } }),
        ToolDef("probe_compare", "Compare baseline and current sessions for improvements and regressions.", new { type = "object", required = new[] { "baseline", "current" }, properties = new { baseline = new { type = "string" }, current = new { type = "string" } } }),
        ToolDef("probe_query", "Filter session invocations by method, type, or namespace.", new { type = "object", properties = new { session = new { type = "string" }, method = new { type = "string" }, type = new { type = "string" }, @namespace = new { type = "string" } } }),
        ToolDef("probe_collect_control", "Control live local collector (start, stop, pause, resume, clear, mark, status, processes). When workspace is provided without pipe, automatically resolves the workspace's PROBE_COLLECTOR_PIPE and warns on mismatches; status reports exact pipe, source, and active session.", new { type = "object", required = new[] { "action" }, properties = new { action = new { type = "string" }, session = new { type = "string" }, scenario = new { type = "string" }, workspace = new { type = "string" }, manifest = new { type = "string" }, pipe = new { type = "string" }, name = new { type = "string" }, shutdown = new { type = "boolean" } } }),
        ToolDef("probe_probes_control", "Inspect or toggle live probes without restarting the app (list, enable, disable, reset). Accepts optional workspace to auto-resolve the collector pipe.", new { type = "object", required = new[] { "action" }, properties = new { action = new { type = "string" }, id = new { type = "string" }, method = new { type = "string" }, type = new { type = "string" }, @namespace = new { type = "string" }, project = new { type = "string" }, workspace = new { type = "string" }, pipe = new { type = "string" } } })
    ];

    private static object ToolDef(string name, string description, object inputSchema) => new
    {
        name,
        description,
        inputSchema
    };
}
