using System.Globalization;
using System.Text;
using Probe.Core.Collector;
using Probe.Core.Diagnostics;
using Probe.Core.Manifest;
using Probe.Core.Planning;
using Probe.Core.Telemetry;

namespace Probe.Analysis;

public sealed class SessionAnalyzer
{
    public AnalysisReport Analyze(
        ProbeManifest manifest,
        IReadOnlyList<ProbeEvent> events,
        IReadOnlyList<RuntimeProcessStats> processStats,
        SessionMetadata? metadata = null,
        int topHotspots = 20,
        int maxTreeDepth = 16,
        IReadOnlyList<ScenarioMarker>? markers = null,
        IReadOnlyList<RuntimeDiagnosticsSample>? diagnosticsSamples = null,
        IReadOnlyList<BrowserPaintMeasurement>? browserMeasurements = null)
    {
        var probeMap = manifest.Probes.ToDictionary(p => p.ProbeId, StringComparer.Ordinal);
        var quality = new SessionQuality
        {
            DroppedEvents = processStats.Sum(s => s.DroppedEvents),
            WriteErrors = processStats.Sum(s => s.WriteErrors),
            StaleSourcesDetected = StalenessChecker.Check(manifest).Count > 0
        };

        if (quality.DroppedEvents > 0)
        {
            quality.Notes.Add($"{quality.DroppedEvents} event(s) were dropped due to bounded channel overflow; call trees and totals may be incomplete.");
        }
        if (quality.StaleSourcesDetected)
        {
            quality.Notes.Add("Original source files have changed since this session was instrumented.");
        }

        // Index events by (ProcessId, InvocationId) and by (TraceId, SpanId) for cross-process W3C stitching
        var eventByKey = new Dictionary<(int ProcessId, long InvocationId), ProbeEvent>();
        var eventByTraceSpan = new Dictionary<(string TraceId, string SpanId), ProbeEvent>();
        var childrenByParent = new Dictionary<(int ProcessId, long InvocationId), List<ProbeEvent>>();

        foreach (var ev in events)
        {
            if (ev.EndTimestamp < ev.StartTimestamp || ev.TimestampFrequency <= 0)
            {
                quality.IncompleteSpans++;
            }

            if (!probeMap.ContainsKey(ev.ProbeId))
            {
                quality.UnknownProbeEvents++;
            }

            var key = (ev.ProcessId, ev.InvocationId);
            eventByKey[key] = ev;

            if (!string.IsNullOrEmpty(ev.TraceId) && !string.IsNullOrEmpty(ev.SpanId))
            {
                eventByTraceSpan[(ev.TraceId, ev.SpanId)] = ev;
            }

            if (ev.ParentInvocationId.HasValue)
            {
                var parentKey = (ev.ProcessId, ev.ParentInvocationId.Value);
                if (!childrenByParent.TryGetValue(parentKey, out var list))
                {
                    list = [];
                    childrenByParent[parentKey] = list;
                }
                list.Add(ev);
            }
        }

        // Identify roots, cross-process W3C child links, and orphan spans
        var rootEvents = new List<ProbeEvent>();
        var crossProcessLinksByTrace = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var ev in events)
        {
            if (!ev.ParentInvocationId.HasValue)
            {
                // Attempt W3C cross-process parent linkage via (TraceId, ParentSpanId)
                if (!string.IsNullOrEmpty(ev.TraceId) &&
                    !string.IsNullOrEmpty(ev.ParentSpanId) &&
                    eventByTraceSpan.TryGetValue((ev.TraceId, ev.ParentSpanId), out var remoteParent) &&
                    remoteParent.ProcessId != ev.ProcessId)
                {
                    var remoteKey = (remoteParent.ProcessId, remoteParent.InvocationId);
                    if (!childrenByParent.TryGetValue(remoteKey, out var list))
                    {
                        list = [];
                        childrenByParent[remoteKey] = list;
                    }
                    list.Add(ev);
                    crossProcessLinksByTrace[ev.TraceId] = crossProcessLinksByTrace.GetValueOrDefault(ev.TraceId) + 1;
                }
                else
                {
                    rootEvents.Add(ev);
                }
            }
            else if (!eventByKey.ContainsKey((ev.ProcessId, ev.ParentInvocationId.Value)))
            {
                quality.OrphanSpans++;
                rootEvents.Add(ev);
            }
        }

        if (quality.OrphanSpans > 0)
        {
            quality.Notes.Add($"{quality.OrphanSpans} span(s) referenced missing parent invocations.");
        }

        // Compute exclusive elapsed and parallel overlap for every invocation
        var exclusiveMsByKey = new Dictionary<(int ProcessId, long InvocationId), double>();
        var overlapMsByKey = new Dictionary<(int ProcessId, long InvocationId), double>();

        foreach (var ev in events)
        {
            var key = (ev.ProcessId, ev.InvocationId);
            var freq = ev.TimestampFrequency > 0 ? (double)ev.TimestampFrequency : 10_000_000.0;

            childrenByParent.TryGetValue(key, out var directChildren);
            // Only subtract same-process direct children via monotonic ticks so cross-process
            // clocks/frequencies never skew exclusive elapsed time.
            var childIntervals = directChildren is null
                ? Enumerable.Empty<(long Start, long End)>()
                : directChildren
                    .Where(c => c.ProcessId == ev.ProcessId)
                    .Select(c => (c.StartTimestamp, c.EndTimestamp));

            var union = IntervalUnionCalculator.Compute(ev.StartTimestamp, ev.EndTimestamp, childIntervals);
            exclusiveMsByKey[key] = Math.Round(union.ExclusiveTicks * 1000.0 / freq, 4);
            overlapMsByKey[key] = Math.Round(union.ParallelOverlapTicks * 1000.0 / freq, 4);
        }

        // Session wall-clock duration
        double sessionDurationMs = 0;
        long minStartUtcTicks = events.Count > 0 ? events.Min(e => e.StartUtcTicks) : 0;
        if (events.Count > 0)
        {
            var minUtc = events.Min(e => e.StartUtcTicks);
            var maxEndUtc = events.Max(e => e.StartUtcTicks + (long)(e.DurationMs * TimeSpan.TicksPerMillisecond));
            sessionDurationMs = Math.Round(Math.Max(0, (maxEndUtc - minUtc) / (double)TimeSpan.TicksPerMillisecond), 3);
        }

        // Build call tree
        var callTree = rootEvents
            .OrderBy(e => e.StartUtcTicks)
            .ThenBy(e => e.InvocationId)
            .Select(r => BuildTreeNode(r, minStartUtcTicks, probeMap, childrenByParent, exclusiveMsByKey, overlapMsByKey, currentDepth: 1, maxDepth: maxTreeDepth))
            .ToList();

        // Aggregate per probe/symbol
        var symbolStatsList = new List<SymbolStats>();
        foreach (var group in events.GroupBy(e => e.ProbeId, StringComparer.Ordinal))
        {
            probeMap.TryGetValue(group.Key, out var meta);
            var durations = group.Select(e => e.DurationMs).OrderBy(d => d).ToList();
            var totalElapsed = durations.Sum();
            var totalExclusive = group.Sum(e => exclusiveMsByKey[(e.ProcessId, e.InvocationId)]);
            var totalOverlap = group.Sum(e => overlapMsByKey[(e.ProcessId, e.InvocationId)]);
            var probeKind = meta?.ProbeKind ?? group.First().EventType;

            long? totalIterations = null;
            double? avgIterMs = null;
            double? maxIterMs = null;
            if (group.Any(e => e.IterationCount.HasValue))
            {
                var iterSum = group.Sum(e => e.IterationCount ?? 0);
                totalIterations = iterSum;
                avgIterMs = iterSum > 0 ? Math.Round(totalElapsed / iterSum, 4) : 0;
                maxIterMs = Math.Round(group.Max(e => e.MaxIterationMs ?? 0), 4);
            }

            symbolStatsList.Add(new SymbolStats
            {
                ProbeId = group.Key,
                ProbeKind = probeKind,
                Symbol = meta?.SymbolDisplay ?? group.Key,
                Signature = meta?.Signature ?? group.Key,
                Namespace = meta?.Namespace ?? string.Empty,
                Type = meta?.Type ?? string.Empty,
                Method = meta?.Method ?? group.Key,
                File = meta?.RelativeFilePath ?? string.Empty,
                Line = meta?.StartLine ?? 0,
                IsAsync = meta?.IsAsync ?? false,
                Calls = durations.Count,
                TotalElapsedMs = Math.Round(totalElapsed, 3),
                MinMs = Math.Round(durations[0], 3),
                MaxMs = Math.Round(durations[^1], 3),
                MeanMs = Math.Round(totalElapsed / durations.Count, 3),
                MedianMs = Math.Round(IntervalUnionCalculator.Percentile(durations, 0.50), 3),
                P90Ms = Math.Round(IntervalUnionCalculator.Percentile(durations, 0.90), 3),
                P95Ms = Math.Round(IntervalUnionCalculator.Percentile(durations, 0.95), 3),
                P99Ms = Math.Round(IntervalUnionCalculator.Percentile(durations, 0.99), 3),
                TotalExclusiveMs = Math.Round(totalExclusive, 3),
                TotalParallelOverlapMs = Math.Round(totalOverlap, 3),
                TotalIterations = totalIterations,
                AvgIterationMs = avgIterMs,
                MaxIterationMs = maxIterMs,
                ExceptionCount = group.Count(e => e.Outcome == ProbeEventOutcome.Faulted),
                CancellationCount = group.Count(e => e.Outcome == ProbeEventOutcome.Canceled),
                AvailableProbeTypes = meta?.AvailableProbeTypes ?? []
            });
        }

        symbolStatsList = symbolStatsList
            .OrderByDescending(s => s.TotalElapsedMs)
            .ThenBy(s => s.Symbol, StringComparer.Ordinal)
            .ToList();

        var hotspots = symbolStatsList
            .Take(Math.Max(1, topHotspots))
            .Select(s => new HotspotEntry
            {
                ProbeId = s.ProbeId,
                ProbeKind = s.ProbeKind,
                Symbol = s.Symbol,
                Signature = s.Signature,
                DurationMs = s.TotalElapsedMs,
                Calls = s.Calls,
                File = s.File,
                Line = s.Line,
                UnexplainedElapsedMs = s.TotalExclusiveMs,
                ParallelOverlapMs = s.TotalParallelOverlapMs,
                MeanMs = s.MeanMs,
                P95Ms = s.P95Ms,
                MaxMs = s.MaxMs,
                TotalIterations = s.TotalIterations,
                AvgIterationMs = s.AvgIterationMs,
                MaxIterationMs = s.MaxIterationMs,
                Exceptions = s.ExceptionCount,
                Cancellations = s.CancellationCount,
                AvailableProbeTypes = s.AvailableProbeTypes
            })
            .ToList();

        // Build distributed trace summaries for traces spanning multiple processes
        var distributedTraces = events
            .Where(e => !string.IsNullOrEmpty(e.TraceId))
            .GroupBy(e => e.TraceId, StringComparer.Ordinal)
            .Select(g =>
            {
                var pids = g.Select(e => e.ProcessId).Distinct().OrderBy(p => p).ToList();
                var minT = g.Min(e => e.StartUtcTicks);
                var maxT = g.Max(e => e.StartUtcTicks + (long)(e.DurationMs * TimeSpan.TicksPerMillisecond));
                return new DistributedTraceSummary
                {
                    TraceId = g.Key,
                    ProcessIds = pids,
                    SpanCount = g.Count(),
                    DurationMs = Math.Round(Math.Max(0, (maxT - minT) / (double)TimeSpan.TicksPerMillisecond), 3),
                    CrossProcessLinks = crossProcessLinksByTrace.GetValueOrDefault(g.Key)
                };
            })
            .Where(t => t.ProcessIds.Count > 1)
            .OrderByDescending(t => t.DurationMs)
            .ToList();

        var blazorDiagnostics = BlazorDiagnosticsAnalyzer.Analyze(manifest, symbolStatsList, callTree);
        var runtimeDiagnostics = BuildRuntimeDiagnosticsSummary(diagnosticsSamples);
        var browserCorrelations = BuildBrowserCorrelations(browserMeasurements, events);

        return new AnalysisReport
        {
            Session = metadata?.SessionId ?? manifest.Session,
            Scenario = metadata?.Scenario,
            DurationMs = sessionDurationMs,
            EventCount = events.Count,
            Hotspots = hotspots,
            Symbols = symbolStatsList,
            CallTree = callTree,
            Markers = markers?.ToList() ?? [],
            DistributedTraces = distributedTraces,
            BlazorDiagnostics = blazorDiagnostics,
            RuntimeDiagnostics = runtimeDiagnostics,
            BrowserCorrelations = browserCorrelations,
            Quality = quality
        };
    }

    private static RuntimeDiagnosticsSummary? BuildRuntimeDiagnosticsSummary(
        IReadOnlyList<RuntimeDiagnosticsSample>? samples)
    {
        if (samples is null || samples.Count == 0)
        {
            return null;
        }

        var cpuVals = samples.Where(s => s.CpuUsagePercent.HasValue).Select(s => s.CpuUsagePercent!.Value).ToList();
        var wsVals = samples.Where(s => s.WorkingSetMb.HasValue).Select(s => s.WorkingSetMb!.Value).ToList();
        var heapVals = samples.Where(s => s.GcHeapSizeMb.HasValue).Select(s => s.GcHeapSizeMb!.Value).ToList();

        long gen0Delta = 0, gen1Delta = 0, gen2Delta = 0, lockDelta = 0;
        foreach (var byPid in samples.GroupBy(s => s.ProcessId))
        {
            var ordered = byPid.OrderBy(s => s.TimestampUtcTicks).ToList();
            var g0 = ordered.Where(s => s.Gen0Collections.HasValue).Select(s => s.Gen0Collections!.Value).ToList();
            var g1 = ordered.Where(s => s.Gen1Collections.HasValue).Select(s => s.Gen1Collections!.Value).ToList();
            var g2 = ordered.Where(s => s.Gen2Collections.HasValue).Select(s => s.Gen2Collections!.Value).ToList();
            var lc = ordered.Where(s => s.LockContentionCount.HasValue).Select(s => s.LockContentionCount!.Value).ToList();

            if (g0.Count >= 2) gen0Delta += Math.Max(0, g0[^1] - g0[0]); else if (g0.Count == 1) gen0Delta += g0[0];
            if (g1.Count >= 2) gen1Delta += Math.Max(0, g1[^1] - g1[0]); else if (g1.Count == 1) gen1Delta += g1[0];
            if (g2.Count >= 2) gen2Delta += Math.Max(0, g2[^1] - g2[0]); else if (g2.Count == 1) gen2Delta += g2[0];
            if (lc.Count >= 2) lockDelta += Math.Max(0, lc[^1] - lc[0]); else if (lc.Count == 1) lockDelta += lc[0];
        }

        return new RuntimeDiagnosticsSummary
        {
            SampleCount = samples.Count,
            PeakCpuPercent = cpuVals.Count > 0 ? Math.Round(cpuVals.Max(), 2) : null,
            MeanCpuPercent = cpuVals.Count > 0 ? Math.Round(cpuVals.Average(), 2) : null,
            PeakWorkingSetMb = wsVals.Count > 0 ? Math.Round(wsVals.Max(), 2) : null,
            PeakGcHeapMb = heapVals.Count > 0 ? Math.Round(heapVals.Max(), 2) : null,
            Gen0Delta = gen0Delta,
            Gen1Delta = gen1Delta,
            Gen2Delta = gen2Delta,
            PeakAllocationRateBytes = samples.Where(s => s.AllocationRateBytes.HasValue).Select(s => s.AllocationRateBytes!.Value).DefaultIfEmpty(0).Max(),
            LockContentionDelta = lockDelta,
            PeakThreadPoolThreads = samples.Where(s => s.ThreadPoolThreadCount.HasValue).Select(s => s.ThreadPoolThreadCount!.Value).DefaultIfEmpty(0).Max(),
            PeakThreadPoolQueueLength = samples.Where(s => s.ThreadPoolQueueLength.HasValue).Select(s => s.ThreadPoolQueueLength!.Value).DefaultIfEmpty(0).Max(),
            RuntimeExceptionCount = samples.Where(s => s.ExceptionCount.HasValue).Sum(s => s.ExceptionCount!.Value)
        };
    }

    private static List<BrowserCorrelationEntry> BuildBrowserCorrelations(
        IReadOnlyList<BrowserPaintMeasurement>? measurements,
        IReadOnlyList<ProbeEvent> events)
    {
        if (measurements is null || measurements.Count == 0)
        {
            return [];
        }

        var list = new List<BrowserCorrelationEntry>(measurements.Count);
        foreach (var m in measurements)
        {
            var browserMs = Math.Round(m.ActionToPaintMs, 3);

            if (string.IsNullOrWhiteSpace(m.TraceId))
            {
                list.Add(new BrowserCorrelationEntry
                {
                    Scenario = m.Scenario,
                    Url = m.Url,
                    TraceId = null,
                    Status = BrowserCorrelationStatus.MissingTraceId,
                    StatusReason = "Browser measurement has no traceId; server duration and residual cannot be attributed.",
                    MatchedSpanCount = 0,
                    BrowserActionToPaintMs = browserMs,
                    FirstContentfulPaintMs = m.FirstContentfulPaintMs,
                    LargestContentfulPaintMs = m.LargestContentfulPaintMs,
                    ServerSpanEnvelopeMs = null,
                    ResidualMs = null
                });
                continue;
            }

            var traceEvents = events
                .Where(e => string.Equals(e.TraceId, m.TraceId, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (traceEvents.Count == 0)
            {
                list.Add(new BrowserCorrelationEntry
                {
                    Scenario = m.Scenario,
                    Url = m.Url,
                    TraceId = m.TraceId,
                    Status = BrowserCorrelationStatus.UnmatchedTraceId,
                    StatusReason = $"No recorded server spans matched traceId '{m.TraceId}'.",
                    MatchedSpanCount = 0,
                    BrowserActionToPaintMs = browserMs,
                    FirstContentfulPaintMs = m.FirstContentfulPaintMs,
                    LargestContentfulPaintMs = m.LargestContentfulPaintMs,
                    ServerSpanEnvelopeMs = null,
                    ResidualMs = null
                });
                continue;
            }

            var minT = traceEvents.Min(e => e.StartUtcTicks);
            var maxT = traceEvents.Max(e => e.StartUtcTicks + (long)Math.Round(e.DurationMs * TimeSpan.TicksPerMillisecond));
            var envelopeMs = Math.Round(Math.Max(0.0, (maxT - minT) / (double)TimeSpan.TicksPerMillisecond), 3);

            if (envelopeMs > browserMs)
            {
                list.Add(new BrowserCorrelationEntry
                {
                    Scenario = m.Scenario,
                    Url = m.Url,
                    TraceId = m.TraceId,
                    Status = BrowserCorrelationStatus.InconsistentWindow,
                    StatusReason = string.Create(CultureInfo.InvariantCulture,
                        $"Matched server span envelope ({envelopeMs:F3} ms) exceeds browser action-to-paint ({browserMs:F3} ms); windows are inconsistent."),
                    MatchedSpanCount = traceEvents.Count,
                    BrowserActionToPaintMs = browserMs,
                    FirstContentfulPaintMs = m.FirstContentfulPaintMs,
                    LargestContentfulPaintMs = m.LargestContentfulPaintMs,
                    ServerSpanEnvelopeMs = envelopeMs,
                    ResidualMs = null
                });
                continue;
            }

            var residualMs = Math.Round(browserMs - envelopeMs, 3);
            list.Add(new BrowserCorrelationEntry
            {
                Scenario = m.Scenario,
                Url = m.Url,
                TraceId = m.TraceId,
                Status = BrowserCorrelationStatus.Matched,
                StatusReason = $"Matched {traceEvents.Count} server span(s) on traceId '{m.TraceId}'.",
                MatchedSpanCount = traceEvents.Count,
                BrowserActionToPaintMs = browserMs,
                FirstContentfulPaintMs = m.FirstContentfulPaintMs,
                LargestContentfulPaintMs = m.LargestContentfulPaintMs,
                ServerSpanEnvelopeMs = envelopeMs,
                ResidualMs = residualMs
            });
        }

        return list;
    }

    public QueryResult Query(
        ProbeManifest manifest,
        IReadOnlyList<ProbeEvent> events,
        IReadOnlyList<RuntimeProcessStats> processStats,
        QueryFilter filter,
        SessionMetadata? metadata = null)
    {
        var fullReport = Analyze(manifest, events, processStats, metadata, topHotspots: int.MaxValue, maxTreeDepth: 64);
        var probeMap = manifest.Probes.ToDictionary(p => p.ProbeId, StringComparer.Ordinal);
        var exclusiveLookup = new Dictionary<(int, long), double>();
        FlattenExclusiveLookup(fullReport.CallTree, exclusiveLookup);

        var matchedSymbols = fullReport.Symbols.Where(s => MatchesFilter(s, filter)).ToList();
        var matchedProbeIds = matchedSymbols.Select(s => s.ProbeId).ToHashSet(StringComparer.Ordinal);

        var matchedInvocations = new List<QueriedInvocation>();
        foreach (var ev in events)
        {
            if (!matchedProbeIds.Contains(ev.ProbeId))
            {
                continue;
            }
            if (filter.Outcome.HasValue && ev.Outcome != filter.Outcome.Value)
            {
                continue;
            }
            if (filter.MinDurationMs.HasValue && ev.DurationMs < filter.MinDurationMs.Value)
            {
                continue;
            }

            probeMap.TryGetValue(ev.ProbeId, out var meta);
            exclusiveLookup.TryGetValue((ev.ProcessId, ev.InvocationId), out var excl);

            matchedInvocations.Add(new QueriedInvocation
            {
                InvocationId = ev.InvocationId,
                ParentInvocationId = ev.ParentInvocationId,
                ProbeId = ev.ProbeId,
                Symbol = meta?.SymbolDisplay ?? ev.ProbeId,
                File = meta?.RelativeFilePath ?? string.Empty,
                Line = meta?.StartLine ?? 0,
                DurationMs = Math.Round(ev.DurationMs, 3),
                ExclusiveElapsedMs = Math.Round(excl, 3),
                Outcome = ev.Outcome,
                ExceptionType = ev.ExceptionType,
                ThreadId = ev.ThreadId
            });
        }

        return new QueryResult
        {
            Session = fullReport.Session,
            MatchedEventCount = matchedInvocations.Count,
            MatchedSymbols = matchedSymbols,
            Invocations = matchedInvocations.OrderByDescending(i => i.DurationMs).ToList()
        };
    }

    private static bool MatchesFilter(SymbolStats s, QueryFilter f)
    {
        if (!string.IsNullOrWhiteSpace(f.ProbeId) &&
            !string.Equals(s.ProbeId, f.ProbeId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (!string.IsNullOrWhiteSpace(f.MethodPattern) &&
            !GlobMatcher.IsMatch(s.Method, f.MethodPattern) &&
            !GlobMatcher.IsMatch(s.Symbol, f.MethodPattern) &&
            !s.Method.Contains(f.MethodPattern, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (!string.IsNullOrWhiteSpace(f.TypePattern) &&
            !GlobMatcher.IsMatch(s.Type, f.TypePattern) &&
            !s.Type.Contains(f.TypePattern, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (!string.IsNullOrWhiteSpace(f.NamespacePattern) &&
            !GlobMatcher.IsMatch(s.Namespace, f.NamespacePattern) &&
            !s.Namespace.Contains(f.NamespacePattern, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return true;
    }

    private static void FlattenExclusiveLookup(IEnumerable<CallTreeNode> nodes, Dictionary<(int, long), double> map)
    {
        foreach (var n in nodes)
        {
            map[(n.ProcessId, n.InvocationId)] = n.ExclusiveElapsedMs;
            FlattenExclusiveLookup(n.Children, map);
        }
    }

    private static CallTreeNode BuildTreeNode(
        ProbeEvent ev,
        long minStartUtcTicks,
        Dictionary<string, ProbeMetadata> probeMap,
        Dictionary<(int, long), List<ProbeEvent>> childrenByParent,
        Dictionary<(int, long), double> exclusiveMsByKey,
        Dictionary<(int, long), double> overlapMsByKey,
        int currentDepth,
        int maxDepth,
        int? parentProcessId = null)
    {
        probeMap.TryGetValue(ev.ProbeId, out var meta);
        var key = (ev.ProcessId, ev.InvocationId);

        var node = new CallTreeNode
        {
            InvocationId = ev.InvocationId,
            ProcessId = ev.ProcessId,
            TraceId = ev.TraceId,
            SpanId = ev.SpanId,
            IsCrossProcessChild = parentProcessId.HasValue && parentProcessId.Value != ev.ProcessId,
            ProbeId = ev.ProbeId,
            ProbeKind = meta?.ProbeKind ?? ev.EventType,
            Symbol = meta?.SymbolDisplay ?? ev.ProbeId,
            Signature = meta?.Signature ?? ev.ProbeId,
            File = meta?.RelativeFilePath ?? string.Empty,
            Line = meta?.StartLine ?? 0,
            StartOffsetMs = Math.Round((ev.StartUtcTicks - minStartUtcTicks) / (double)TimeSpan.TicksPerMillisecond, 3),
            DurationMs = Math.Round(ev.DurationMs, 3),
            ExclusiveElapsedMs = exclusiveMsByKey[key],
            ParallelOverlapMs = overlapMsByKey[key],
            IterationCount = ev.IterationCount,
            MaxIterationMs = ev.MaxIterationMs,
            Outcome = ev.Outcome,
            ExceptionType = ev.ExceptionType,
            ThreadId = ev.ThreadId
        };

        if (currentDepth < maxDepth && childrenByParent.TryGetValue(key, out var children))
        {
            foreach (var child in children.OrderBy(c => c.StartUtcTicks).ThenBy(c => c.StartTimestamp).ThenBy(c => c.InvocationId))
            {
                node.Children.Add(BuildTreeNode(
                    child,
                    minStartUtcTicks,
                    probeMap,
                    childrenByParent,
                    exclusiveMsByKey,
                    overlapMsByKey,
                    currentDepth + 1,
                    maxDepth,
                    ev.ProcessId));
            }
        }

        return node;
    }
}

public static class MarkdownReportExporter
{
    public static string Export(AnalysisReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# Probe.NET Performance Report — `{report.Session}`");
        sb.AppendLine();
        if (!string.IsNullOrWhiteSpace(report.Scenario))
        {
            sb.AppendLine($"- **Scenario**: {report.Scenario}");
        }
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"- **Observed Session Duration**: {report.DurationMs:F2} ms"));
        sb.AppendLine($"- **Recorded Events**: {report.EventCount}");
        sb.AppendLine($"- **Data Quality**: Dropped={report.Quality.DroppedEvents}, IncompleteSpans={report.Quality.IncompleteSpans}, OrphanSpans={report.Quality.OrphanSpans}, StaleSources={report.Quality.StaleSourcesDetected}");
        sb.AppendLine();
        sb.AppendLine($"> {report.MeasurementNote}");
        sb.AppendLine();

        sb.AppendLine("## Top Hotspots");
        sb.AppendLine();
        sb.AppendLine("| Symbol | Calls | Total Elapsed (ms) | Unexplained Elapsed (ms) | Parallel Overlap (ms) | Mean (ms) | P95 (ms) | Location | Available Probes |");
        sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|---|---|");
        foreach (var h in report.Hotspots)
        {
            var probes = h.AvailableProbeTypes.Count > 0 ? string.Join(", ", h.AvailableProbeTypes) : "-";
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"| `{h.Symbol}` | {h.Calls} | {h.DurationMs:F2} | {h.UnexplainedElapsedMs:F2} | {h.ParallelOverlapMs:F2} | {h.MeanMs:F2} | {h.P95Ms:F2} | `{h.File}:{h.Line}` | {probes} |"));
        }

        sb.AppendLine();
        sb.AppendLine("## Execution Call Tree");
        sb.AppendLine();
        sb.AppendLine("```text");
        foreach (var root in report.CallTree)
        {
            AppendTreeNode(sb, root, indent: 0);
        }
        sb.AppendLine("```");

        if (report.DistributedTraces.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## Distributed Traces");
            sb.AppendLine();
            foreach (var dt in report.DistributedTraces)
            {
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                    $"- Trace `{dt.TraceId}`: PIDs=[{string.Join(", ", dt.ProcessIds)}], spans={dt.SpanCount}, crossProcessLinks={dt.CrossProcessLinks}, duration={dt.DurationMs:F2}ms"));
            }
        }

        if (report.BlazorDiagnostics is not null)
        {
            sb.AppendLine();
            sb.AppendLine("## Blazor Diagnostics");
            sb.AppendLine();
            sb.AppendLine($"> {report.BlazorDiagnostics.RenderBoundaryNote}");
            sb.AppendLine();
            foreach (var f in report.BlazorDiagnostics.Findings)
            {
                sb.AppendLine($"- **[{f.Kind}]** `{f.Symbol}` ({f.File}:{f.Line}): {f.Detail}");
            }
        }

        if (report.BrowserCorrelations.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## Browser-to-Server Correlation");
            sb.AppendLine();
            sb.AppendLine("| Scenario | Status | Browser (ms) | Server Envelope (ms) | Residual (ms) | Reason |");
            sb.AppendLine("|---|---|---:|---:|---:|---|");
            foreach (var b in report.BrowserCorrelations)
            {
                var srvText = b.ServerSpanEnvelopeMs.HasValue
                    ? string.Create(CultureInfo.InvariantCulture, $"{b.ServerSpanEnvelopeMs.Value:F2}")
                    : "unknown";
                var resText = b.ResidualMs.HasValue
                    ? string.Create(CultureInfo.InvariantCulture, $"{b.ResidualMs.Value:F2}")
                    : "unknown";
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                    $"| {b.Scenario} | `{b.Status}` | {b.BrowserActionToPaintMs:F2} | {srvText} | {resText} | {b.StatusReason} |"));
            }
        }

        return sb.ToString();
    }

    public static void AppendTreeNode(StringBuilder sb, CallTreeNode node, int indent)
    {
        var prefix = new string(' ', indent * 2);
        var outcomeSuffix = node.Outcome == ProbeEventOutcome.Completed
            ? string.Empty
            : $" [{node.Outcome}{(node.ExceptionType is not null ? ": " + node.ExceptionType : string.Empty)}]";
        var overlapSuffix = node.ParallelOverlapMs > 0.1
            ? string.Create(CultureInfo.InvariantCulture, $" overlap={node.ParallelOverlapMs:F2}ms")
            : string.Empty;
        var loopSuffix = node.IterationCount.HasValue
            ? string.Create(CultureInfo.InvariantCulture, $" iters={node.IterationCount.Value} maxIter={node.MaxIterationMs ?? 0:F2}ms")
            : string.Empty;

        var crossProcSuffix = node.IsCrossProcessChild
            ? $" [remote pid={node.ProcessId}]"
            : string.Empty;

        sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"{prefix}- {node.Symbol} total={node.DurationMs:F2}ms excl={node.ExclusiveElapsedMs:F2}ms{overlapSuffix}{loopSuffix}{crossProcSuffix}{outcomeSuffix} ({node.File}:{node.Line})"));
        foreach (var child in node.Children)
        {
            AppendTreeNode(sb, child, indent + 1);
        }
    }
}
