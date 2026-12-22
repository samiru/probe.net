# Probe.NET Architecture Guide

For the full system overview and verified environment details, see [ARCHITECTURE.md](../ARCHITECTURE.md) and [DECISIONS.md](../DECISIONS.md).

## Component Responsibilities

| Component | Target Framework | Dependencies | Responsibility |
|---|---|---|---|
| `Probe.Core` | `net10.0` | None | Domain DTOs, JSON instrumentation plan schema & validator, glob matching, SHA-256 checksums, probe manifest, telemetry contracts |
| `Probe.Runtime` | `net8.0` | None | Injected in-process runtime (`ProbeScope`, `AsyncLocal` invocation frames, bounded channel JSONL writer, dynamic probe toggles) |
| `Probe.Roslyn` | `net10.0` | Roslyn `5.0.0`, `Microsoft.Build.Locator` `1.7.8` | Solution/project loading, symbol inspection, plan matching/preview, `MethodProbeRewriter`, in-memory compilation validation |
| `Probe.Build` | `net10.0` | `Probe.Core`, `Probe.Roslyn`, `Probe.Runtime` | Disposable isolated workspace cloning, ancestor MSBuild file preservation, `Probe.Runtime.dll` reference injection, `dotnet build` execution |
| `Probe.Collector` | `net10.0` | `Probe.Core` | Session storage (`session.json`, `manifest.json`, `events*.jsonl`, `stats*.json`), `latest` resolution, instrumented process launching |
| `Probe.Analysis` | `net10.0` | `Probe.Core` | Call tree reconstruction, interval-union exclusive elapsed calculation, percentiles, hotspots, filtered queries, Markdown/JSON export |
| `Probe.Cli` | `net10.0` | All toolkit libs | Deterministic `probe` CLI with human-readable default output and strict JSON stdout / diagnostic stderr |
