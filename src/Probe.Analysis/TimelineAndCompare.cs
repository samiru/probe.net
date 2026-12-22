using Probe.Core.Collector;
using Probe.Core.Manifest;
using Probe.Core.Telemetry;

namespace Probe.Analysis;

public sealed class TimelineEntry
{
    public string Kind { get; set; } = "span"; // "span" | "marker"
    public double StartOffsetMs { get; set; }
    public double? EndOffsetMs { get; set; }
    public double? DurationMs { get; set; }
    public double? ExclusiveElapsedMs { get; set; }
    public int? ProcessId { get; set; }
    public int? ThreadId { get; set; }
    public long? InvocationId { get; set; }
    public long? ParentInvocationId { get; set; }
    public string? ProbeId { get; set; }
    public string? Symbol { get; set; }
    public string? File { get; set; }
    public int? Line { get; set; }
    public ProbeEventOutcome? Outcome { get; set; }
    public string? ExceptionType { get; set; }
    public string? MarkerId { get; set; }
    public string? MarkerName { get; set; }
    public string? MarkerPhase { get; set; }
}

public sealed class TimelineReport
{
    public string Session { get; set; } = string.Empty;
    public double TotalDurationMs { get; set; }
    public int EntryCount { get; set; }
    public List<TimelineEntry> Entries { get; set; } = [];
    public SessionQuality Quality { get; set; } = new();
}

public sealed class SessionComparisonReport
{
    public string BaselineSession { get; set; } = string.Empty;
    public string CurrentSession { get; set; } = string.Empty;
    public double BaselineDurationMs { get; set; }
    public double CurrentDurationMs { get; set; }
    public double DurationDeltaMs { get; set; }
    public double? DurationDeltaPercent { get; set; }
    public int ImprovedCount { get; set; }
    public int RegressedCount { get; set; }
    public int UnchangedCount { get; set; }
    public int AddedCount { get; set; }
    public int RemovedCount { get; set; }
    public List<SymbolComparison> Symbols { get; set; } = [];
    public SessionQuality BaselineQuality { get; set; } = new();
    public SessionQuality CurrentQuality { get; set; } = new();
}

public sealed class SymbolComparison
{
    public string Symbol { get; set; } = string.Empty;
    public string Signature { get; set; } = string.Empty;
    public string File { get; set; } = string.Empty;
    public int Line { get; set; }
    public int BaselineCalls { get; set; }
    public int CurrentCalls { get; set; }
    public double BaselineTotalMs { get; set; }
    public double CurrentTotalMs { get; set; }
    public double TotalDeltaMs { get; set; }
    public double? TotalDeltaPercent { get; set; }
    public double BaselineMeanMs { get; set; }
    public double CurrentMeanMs { get; set; }
    public double BaselineP95Ms { get; set; }
    public double CurrentP95Ms { get; set; }
    public string Classification { get; set; } = "unchanged"; // improved | regressed | unchanged | added | removed
}

public static class TimelineAndComparisonEngine
{
    public static TimelineReport BuildTimeline(
        ProbeManifest manifest,
        IReadOnlyList<ProbeEvent> events,
        IReadOnlyList<RuntimeProcessStats> processStats,
        IReadOnlyList<ScenarioMarker>? markers = null,
        SessionMetadata? metadata = null,
        int limit = 200)
    {
        var analyzer = new SessionAnalyzer();
        var report = analyzer.Analyze(manifest, events, processStats, metadata, topHotspots: int.MaxValue, maxTreeDepth: 64);
        var probeMap = manifest.Probes.ToDictionary(p => p.ProbeId, StringComparer.Ordinal);
        var exclusiveMap = new Dictionary<(int, long), double>();
        FlattenExclusive(report.CallTree, exclusiveMap);

        var markerList = markers ?? [];
        var allTicks = new List<long>();
        allTicks.AddRange(events.Select(e => e.StartUtcTicks));
        allTicks.AddRange(markerList.Select(m => m.TimestampUtcTicks));
        var originUtcTicks = allTicks.Count > 0 ? allTicks.Min() : 0L;

        var entries = new List<TimelineEntry>(events.Count + markerList.Count);

        foreach (var ev in events)
        {
            probeMap.TryGetValue(ev.ProbeId, out var meta);
            exclusiveMap.TryGetValue((ev.ProcessId, ev.InvocationId), out var excl);
            var startOffset = Math.Round((ev.StartUtcTicks - originUtcTicks) / (double)TimeSpan.TicksPerMillisecond, 3);
            var endOffset = Math.Round(startOffset + ev.DurationMs, 3);

            entries.Add(new TimelineEntry
            {
                Kind = "span",
                StartOffsetMs = startOffset,
                EndOffsetMs = endOffset,
                DurationMs = Math.Round(ev.DurationMs, 3),
                ExclusiveElapsedMs = Math.Round(excl, 3),
                ProcessId = ev.ProcessId,
                ThreadId = ev.ThreadId,
                InvocationId = ev.InvocationId,
                ParentInvocationId = ev.ParentInvocationId,
                ProbeId = ev.ProbeId,
                Symbol = meta?.SymbolDisplay ?? ev.ProbeId,
                File = meta?.RelativeFilePath ?? string.Empty,
                Line = meta?.StartLine ?? 0,
                Outcome = ev.Outcome,
                ExceptionType = ev.ExceptionType
            });
        }

        foreach (var m in markerList)
        {
            var offset = Math.Round((m.TimestampUtcTicks - originUtcTicks) / (double)TimeSpan.TicksPerMillisecond, 3);
            entries.Add(new TimelineEntry
            {
                Kind = "marker",
                StartOffsetMs = offset,
                MarkerId = m.MarkerId,
                MarkerName = m.Name,
                MarkerPhase = m.Phase
            });
        }

        var ordered = entries
            .OrderBy(e => e.StartOffsetMs)
            .ThenBy(e => e.Kind == "marker" ? 0 : 1)
            .ThenBy(e => e.InvocationId ?? 0)
            .Take(Math.Max(1, limit))
            .ToList();

        return new TimelineReport
        {
            Session = report.Session,
            TotalDurationMs = report.DurationMs,
            EntryCount = ordered.Count,
            Entries = ordered,
            Quality = report.Quality
        };
    }

    public static SessionComparisonReport Compare(AnalysisReport baseline, AnalysisReport current)
    {
        var baseBySig = baseline.Symbols.ToDictionary(s => s.Signature, StringComparer.Ordinal);
        var currBySig = current.Symbols.ToDictionary(s => s.Signature, StringComparer.Ordinal);
        var allSigs = baseBySig.Keys.Union(currBySig.Keys, StringComparer.Ordinal).ToList();

        var comparisons = new List<SymbolComparison>(allSigs.Count);
        foreach (var sig in allSigs)
        {
            var hasBase = baseBySig.TryGetValue(sig, out var b);
            var hasCurr = currBySig.TryGetValue(sig, out var c);

            var baseTotal = hasBase ? b!.TotalElapsedMs : 0;
            var currTotal = hasCurr ? c!.TotalElapsedMs : 0;
            var deltaMs = Math.Round(currTotal - baseTotal, 3);
            double? deltaPct = hasBase && baseTotal > 0.0001
                ? Math.Round((deltaMs / baseTotal) * 100.0, 2)
                : null;

            string classification;
            if (!hasBase)
            {
                classification = "added";
            }
            else if (!hasCurr)
            {
                classification = "removed";
            }
            else if (Math.Abs(deltaMs) < 1.0 || (deltaPct.HasValue && Math.Abs(deltaPct.Value) < 5.0))
            {
                classification = "unchanged";
            }
            else
            {
                classification = deltaMs < 0 ? "improved" : "regressed";
            }

            var meta = c ?? b!;
            comparisons.Add(new SymbolComparison
            {
                Symbol = meta.Symbol,
                Signature = sig,
                File = meta.File,
                Line = meta.Line,
                BaselineCalls = hasBase ? b!.Calls : 0,
                CurrentCalls = hasCurr ? c!.Calls : 0,
                BaselineTotalMs = baseTotal,
                CurrentTotalMs = currTotal,
                TotalDeltaMs = deltaMs,
                TotalDeltaPercent = deltaPct,
                BaselineMeanMs = hasBase ? b!.MeanMs : 0,
                CurrentMeanMs = hasCurr ? c!.MeanMs : 0,
                BaselineP95Ms = hasBase ? b!.P95Ms : 0,
                CurrentP95Ms = hasCurr ? c!.P95Ms : 0,
                Classification = classification
            });
        }

        comparisons = comparisons
            .OrderByDescending(x => Math.Abs(x.TotalDeltaMs))
            .ThenBy(x => x.Symbol, StringComparer.Ordinal)
            .ToList();

        var sessionDelta = Math.Round(current.DurationMs - baseline.DurationMs, 3);
        double? sessionDeltaPct = baseline.DurationMs > 0.0001
            ? Math.Round((sessionDelta / baseline.DurationMs) * 100.0, 2)
            : null;

        return new SessionComparisonReport
        {
            BaselineSession = baseline.Session,
            CurrentSession = current.Session,
            BaselineDurationMs = baseline.DurationMs,
            CurrentDurationMs = current.DurationMs,
            DurationDeltaMs = sessionDelta,
            DurationDeltaPercent = sessionDeltaPct,
            ImprovedCount = comparisons.Count(x => x.Classification == "improved"),
            RegressedCount = comparisons.Count(x => x.Classification == "regressed"),
            UnchangedCount = comparisons.Count(x => x.Classification == "unchanged"),
            AddedCount = comparisons.Count(x => x.Classification == "added"),
            RemovedCount = comparisons.Count(x => x.Classification == "removed"),
            Symbols = comparisons,
            BaselineQuality = baseline.Quality,
            CurrentQuality = current.Quality
        };
    }

    private static void FlattenExclusive(IEnumerable<CallTreeNode> nodes, Dictionary<(int, long), double> map)
    {
        foreach (var n in nodes)
        {
            map[(n.ProcessId, n.InvocationId)] = n.ExclusiveElapsedMs;
            FlattenExclusive(n.Children, map);
        }
    }
}
