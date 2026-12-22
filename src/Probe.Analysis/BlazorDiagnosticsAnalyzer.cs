using Probe.Core.Manifest;

namespace Probe.Analysis;

public static class BlazorDiagnosticsAnalyzer
{
    private static readonly HashSet<string> LifecycleMethods = new(StringComparer.Ordinal)
    {
        "OnInitialized",
        "OnInitializedAsync",
        "OnParametersSet",
        "OnParametersSetAsync",
        "OnAfterRender",
        "OnAfterRenderAsync",
        "ShouldRender",
        "SetParametersAsync"
    };

    public static BlazorDiagnosticsReport? Analyze(
        ProbeManifest manifest,
        IReadOnlyList<SymbolStats> symbols,
        IReadOnlyList<CallTreeNode> callTree)
    {
        var probeMap = manifest.Probes.ToDictionary(p => p.ProbeId, StringComparer.Ordinal);
        var lifecycleSymbols = symbols
            .Where(s => s.ProbeKind == "method" && LifecycleMethods.Contains(s.Method))
            .ToList();

        var stateHasChangedSymbols = symbols
            .Where(s => s.ProbeKind == "invocation" &&
                        (s.Symbol.Contains("StateHasChanged", StringComparison.Ordinal) ||
                         (probeMap.TryGetValue(s.ProbeId, out var m) &&
                          m.Detail is not null &&
                          m.Detail.Contains("StateHasChanged", StringComparison.Ordinal))))
            .ToList();

        if (lifecycleSymbols.Count == 0 && stateHasChangedSymbols.Count == 0)
        {
            return null;
        }

        var findings = new List<BlazorFinding>();

        foreach (var sym in lifecycleSymbols)
        {
            if (sym.Method is "OnInitialized" or "OnInitializedAsync" && sym.Calls > 1)
            {
                findings.Add(new BlazorFinding
                {
                    Kind = "RepeatedInitialization",
                    Component = sym.Type,
                    Symbol = sym.Symbol,
                    Calls = sym.Calls,
                    File = sym.File,
                    Line = sym.Line,
                    Detail = $"{sym.Symbol} executed {sym.Calls} times (expected once per component instance; check prerendering or key recreation)."
                });
            }
            else if (sym.Method is "OnParametersSet" or "OnParametersSetAsync" && sym.Calls > 1)
            {
                findings.Add(new BlazorFinding
                {
                    Kind = "RepeatedParameterProcessing",
                    Component = sym.Type,
                    Symbol = sym.Symbol,
                    Calls = sym.Calls,
                    File = sym.File,
                    Line = sym.Line,
                    Detail = $"{sym.Symbol} executed {sym.Calls} times; repeated parent renders may be re-triggering work."
                });
            }
            else if (sym.Method is "OnAfterRender" or "OnAfterRenderAsync" && sym.Calls > 2)
            {
                findings.Add(new BlazorFinding
                {
                    Kind = "RepeatedAfterRender",
                    Component = sym.Type,
                    Symbol = sym.Symbol,
                    Calls = sym.Calls,
                    File = sym.File,
                    Line = sym.Line,
                    Detail = $"{sym.Symbol} executed {sym.Calls} times; inspect whether StateHasChanged or parent re-renders cause render loops."
                });
            }
        }

        var totalStateHasChanged = 0;
        foreach (var shc in stateHasChangedSymbols)
        {
            totalStateHasChanged += shc.Calls;
            if (shc.Calls >= 3)
            {
                findings.Add(new BlazorFinding
                {
                    Kind = "ExcessiveRenderRequests",
                    Component = shc.Type,
                    Symbol = shc.Symbol,
                    Calls = shc.Calls,
                    File = shc.File,
                    Line = shc.Line,
                    Detail = $"StateHasChanged was requested {shc.Calls} times at {shc.File}:{shc.Line}; batch state updates before requesting re-render."
                });
            }
        }

        // Detect duplicate child service calls triggered across Blazor lifecycle methods
        var childCallsUnderLifecycle = new Dictionary<string, (int Count, string ParentSummary, string File, int Line)>(StringComparer.Ordinal);
        CollectLifecycleChildCalls(callTree, probeMap, inLifecycle: false, childCallsUnderLifecycle);

        foreach (var (childSig, info) in childCallsUnderLifecycle)
        {
            if (info.Count >= 2)
            {
                findings.Add(new BlazorFinding
                {
                    Kind = "DuplicateLifecycleDataLoading",
                    Component = info.ParentSummary,
                    Symbol = childSig,
                    Calls = info.Count,
                    File = info.File,
                    Line = info.Line,
                    Detail = $"{childSig} was invoked {info.Count} times from Blazor lifecycle methods; verify whether initialization and parameter updates are loading duplicate data."
                });
            }
        }

        return new BlazorDiagnosticsReport
        {
            LifecycleEventCount = lifecycleSymbols.Sum(s => s.Calls),
            StateHasChangedCallCount = totalStateHasChanged,
            Findings = findings
        };
    }

    private static void CollectLifecycleChildCalls(
        IEnumerable<CallTreeNode> nodes,
        Dictionary<string, ProbeMetadata> probeMap,
        bool inLifecycle,
        Dictionary<string, (int Count, string ParentSummary, string File, int Line)> acc)
    {
        foreach (var node in nodes)
        {
            var isLifecycle = node.ProbeKind == "method" &&
                              probeMap.TryGetValue(node.ProbeId, out var meta) &&
                              LifecycleMethods.Contains(meta.Method);

            if (inLifecycle && node.ProbeKind == "method" && !isLifecycle)
            {
                if (acc.TryGetValue(node.Symbol, out var existing))
                {
                    acc[node.Symbol] = (existing.Count + 1, existing.ParentSummary, existing.File, existing.Line);
                }
                else
                {
                    acc[node.Symbol] = (1, "BlazorLifecycle", node.File, node.Line);
                }
            }

            CollectLifecycleChildCalls(node.Children, probeMap, inLifecycle || isLifecycle, acc);
        }
    }
}
