# Probe.NET

**Agent-driven .NET runtime instrumentation toolkit** for selective C# source instrumentation, isolated builds, structured telemetry collection, and iterative performance investigation — without modifying your original source code.

Designed primarily for AI coding agents (such as GitHub Copilot CLI) and directly usable by .NET developers.

---

## Why Probe.NET?

Investigating performance bottlenecks in async .NET applications (ASP.NET Core, Blazor, REST APIs, layered services) usually forces a trade-off between noisy all-or-nothing profilers and manual stopwatch edits that pollute Git history.

Probe.NET bridges that gap with a deterministic, LLM-free CLI and Roslyn pipeline:

- **Zero source mutation** — Original Git working trees and uncommitted developer changes remain untouched. All instrumentation lives in disposable isolated build workspaces.
- **Semantic Roslyn rewriting** — Uses `CSharpSyntaxRewriter` + `SemanticModel` (never regexes or naive text replacement), preserves `#line` source mappings and `#if/#else/#endif` directives, and explicitly skips and reports unsupported constructs instead of rewriting them unsafely.
- **Async- & concurrency-aware** — Correlates nested `async`/`await` and parallel `Task.WhenAll` branches via `AsyncLocal`, and computes exclusive/unexplained elapsed time using the **union of child execution intervals** (never naive subtraction).
- **Progressive disclosure for AI agents** — Outputs compact, structured JSON summaries (`--json` on stdout, diagnostics on stderr) highlighting hotspots, `unexplainedElapsedMs`, `parallelOverlapMs`, data quality counters, and `availableProbeTypes` for the next investigation step.
- **Privacy by default** — Captures no argument values, return values, HTTP bodies, headers, cookies, SQL parameters, connection strings, or exception messages by default. All telemetry stays local.

---

## When to Use Probe.NET vs. Visual Studio / .NET Profilers

Visual Studio and the .NET SDK already provide strong profiling tools (`VSDiagnostics` / VS Performance Profiler Instrumentation, CPU Usage, `dotnet-trace`, `dotnet-counters`, ETW/EventPipe). Probe.NET is **not a replacement** for them — it fills a specific gap for declarative, sub-method, agent-driven investigations:

| Capability | Visual Studio / `dotnet-trace` (ETW / IL) | Probe.NET (Roslyn + Live Collector) |
|---|---|---|
| **Zero build/source transformation** | Strong — runs directly on existing builds | Requires an isolated workspace copy & build |
| **Third-party library & runtime visibility** (EF Core, ASP.NET Core, SQL drivers, JIT/GC stacks) | Full stack visibility via sampling/ETW | Own source code only; external time shows in `unexplainedElapsedMs` + `System.Runtime` counters |
| **Declarative, pre-validated plan (`plan.json`)** | UI / coarse CLI config; no AST `plan preview` | First-class JSON plan with schema validation & symbol/skip preview |
| **Inside-method granularity** (`await`, `loop`, `branch`, `block`, `invocation`, `counter`, safe `value`) | Function boundaries (enter/exit) only | Semantic C# statement/control-flow probes with `#line` preservation |
| **Live probe toggling & scenario control without restart** | Typically requires a new profiling session | Toggle probes (`probes enable/disable`), `clear`, `pause/resume`, and `mark` live over named pipes |
| **External AI agent integration** (Copilot CLI, Claude Code, MCP clients) | `.diagsession` is UI-centric / VS IDE-bound | Deterministic CLI (`--json`) + stdio MCP server (`probe mcp`) with compact summaries & `compare` |

**Recommended hybrid workflow:**
1. **Coarse localization:** Start with Visual Studio CPU Usage or `dotnet-trace` when you do not yet know which layer or third-party library is slow.
2. **Surgical drill-down & regression verification:** Switch to Probe.NET with a targeted `plan.json` on the suspect types/methods to inspect exact `await`/loop/branch timings, mark user scenarios live (including alongside VS F5 debugging), and verify fixes with `probe compare`.

See [docs/limitations.md](docs/limitations.md) and [ADR-014 in DECISIONS.md](DECISIONS.md) for detailed trade-offs.

---

## How It Works

```mermaid
flowchart LR
    Src["Target .NET Solution (read-only)"] --> Inspect["probe inspect / plan preview"]
    Plan["Declarative plan.json"] --> Instrument["probe instrument (Roslyn Rewriter)"]
    Src --> Instrument
    Instrument --> Build["probe build (Isolated Workspace + Probe.Runtime)"]
    Build --> Run["probe run (Bounded Channel -> JSONL)"]
    Run --> Analyze["probe analyze / tree / hotspots / query"]
    Analyze --> Refine["Refine plan.json & iterate"]
```

---

## Quick Start

### Prerequisites

- .NET SDK supporting `net10.0` (verified on .NET SDK `11.0.101`, with `net8.0`–`net10.0` runtimes)
- Windows / PowerShell (architecture is cross-platform where practical)

### Build & Test

```powershell
dotnet restore Probe.sln
dotnet build Probe.sln
dotnet test Probe.sln
```

### Run on the Included Sample App

`samples/Probe.Sample.Api` contains intentional performance bottlenecks (sequential independent `await` calls, parallel `Task.WhenAll` with unexplained parent work, repeated cache-miss service calls, repeated LINQ enumeration, exceptions, and cancellation).

```powershell
# 1. Inspect the sample project
dotnet run --project src/Probe.Cli -- inspect samples/Probe.Sample.Api/Probe.Sample.Api.csproj --json

# 2. Validate and preview the instrumentation plan
dotnet run --project src/Probe.Cli -- plan validate samples/Probe.Sample.Api/sample-plan.json
dotnet run --project src/Probe.Cli -- plan preview samples/Probe.Sample.Api/sample-plan.json

# 3. Create an isolated instrumented build workspace (original source remains unchanged)
dotnet run --project src/Probe.Cli -- instrument samples/Probe.Sample.Api/sample-plan.json
dotnet run --project src/Probe.Cli -- build

# 4. Execute the scenario and collect JSONL telemetry
dotnet run --project src/Probe.Cli -- run --scenario "Load customer dashboard" -- --run-scenario

# 5. Inspect the call tree, hotspots, or filtered queries
dotnet run --project src/Probe.Cli -- tree --session latest --depth 6
dotnet run --project src/Probe.Cli -- analyze --session latest --top 10 --json
dotnet run --project src/Probe.Cli -- query --session latest --method "*Discount*" --json
dotnet run --project src/Probe.Cli -- export --session latest --format markdown

# 6. Dispose generated workspaces and recorded sessions
dotnet run --project src/Probe.Cli -- clean --all
```

### Example Output (`probe tree`)

```text
- OrderDashboardService.LoadDashboardAsync total=460.17ms excl=8.65ms (Services/OrderDashboardService.cs:14)
  - CatalogClient.FetchCustomerProfileAsync total=59.71ms excl=59.71ms (Services/CatalogClient.cs:19)
  - CatalogClient.FetchRecentOrdersAsync total=76.38ms excl=76.38ms (Services/CatalogClient.cs:25)
  - CatalogClient.FetchRecommendationsAsync total=64.69ms excl=64.69ms (Services/CatalogClient.cs:36)
  - PricingService.GetCustomerDiscountAsync total=35.39ms excl=35.39ms (Services/PricingService.cs:8)
  - PricingService.GetCustomerDiscountAsync total=28.54ms excl=28.54ms (Services/PricingService.cs:8)
  - PricingService.GetCustomerDiscountAsync total=34.19ms excl=34.19ms (Services/PricingService.cs:8)
  - PricingService.GetCustomerDiscountAsync total=33.30ms excl=33.30ms (Services/PricingService.cs:8)
  - OrderDashboardService.LoadEnrichedMetricsParallelAsync total=99.25ms excl=43.66ms overlap=54.94ms (Services/OrderDashboardService.cs:73)
    - CatalogClient.FetchMetricBranchAAsync total=55.60ms excl=55.60ms (Services/CatalogClient.cs:42)
    - CatalogClient.FetchMetricBranchBAsync total=54.94ms excl=54.94ms (Services/CatalogClient.cs:48)
  - PricingService.ComputeOrderAnalytics total=9.07ms excl=9.07ms (Services/PricingService.cs:23)
  - OrderDashboardService.FetchFailingAuditAsync total=9.29ms excl=9.29ms [Faulted: System.InvalidOperationException] (Services/OrderDashboardService.cs:85)
  - OrderDashboardService.RunCancelableCheckAsync total=1.70ms excl=1.70ms [Canceled: System.Threading.Tasks.TaskCanceledException] (Services/OrderDashboardService.cs:91)
```

Notice how `LoadEnrichedMetricsParallelAsync` accurately separates `overlap=54.94ms` across the two concurrent `Task.WhenAll` branches from `excl=43.66ms` of unexplained elapsed time inside the parent method.

---

## Declarative Instrumentation Plan

Plans follow [schemas/instrumentation-plan.schema.json](schemas/instrumentation-plan.schema.json):

```json
{
  "version": 1,
  "session": "investigate-sample-dashboard",
  "solution": "Probe.Sample.Api.csproj",
  "targets": [
    {
      "project": "Probe.Sample.Api",
      "namespace": "Probe.Sample.Api.Services",
      "probes": ["method"]
    }
  ],
  "exclude": ["*.Tests", "*.Designer.cs"],
  "options": {
    "captureArguments": false,
    "captureReturnValues": false,
    "captureExceptions": true,
    "captureThreadId": true,
    "captureTimestamp": true
  }
}
```

---

## CLI Commands

| Command | Description |
|---|---|
| `probe inspect <sln\|csproj> [--json]` | Inspect solution/project structure and instrumentable methods |
| `probe symbols --project <path\|name> [--solution <path>] [--json]` | List methods, signatures, locations, and eligibility |
| `probe plan validate <plan.json> [--json]` | Validate plan schema, selectors, and options |
| `probe plan preview <plan.json> [--json]` | Preview matched probes and skipped constructs without writing files |
| `probe instrument <plan.json> [--workspace <dir>] [--vs-profile] [--pipe <prefix>] [--json]` | Rewrite selected targets into an isolated workspace (optionally patching isolated VS launch profiles) |
| `probe prepare-vs [--workspace <dir>] [--session <id>] [--pipe <prefix>] [--json]` | Prepare an isolated workspace for Visual Studio F5 debugging (Workflow B) |
| `probe build [--workspace <dir>] [--session <id>] [--json]` | Compile isolated workspace with portable PDBs and staleness checks |
| `probe run [--workspace <dir>] [--scenario <label>] [--pipe <prefix>\|--attach] [--diagnostics] [--json] -- <args>` | Launch instrumented binary standalone or attached to a live collector (with optional `System.Runtime` diagnostics) |
| `probe playwright import <file.json> [--session <id\|latest>] [--json]` | Import Playwright browser-paint measurements and correlate against server spans |
| `probe mcp` | Start stdio JSON-RPC 2.0 MCP server exposing 14 Probe.NET tools to AI agents |
| `probe collect start\|stop\|pause\|resume\|clear\|mark\|status\|processes [--pipe <prefix>] [--json]` | Control the local user-scoped multi-process telemetry collector |
| `probe probes list\|enable\|disable\|reset [--id\|--method\|--namespace\|--type <pat>] [--json]` | Inspect and toggle compiled-in probes live without restarting the app |
| `probe sessions list [--json]` | List recorded investigation sessions |
| `probe analyze [--session <id\|latest>] [--top <n>] [--json]` | Compact agent-oriented hotspot & quality summary |
| `probe tree [--session <id\|latest>] [--depth <n>] [--json]` | Bounded execution call tree with exclusive time and overlap |
| `probe hotspots [--session <id\|latest>] [--top <n>] [--json]` | Ranked hotspot table |
| `probe timeline [--session <id\|latest>] [--limit <n>] [--json]` | Chronological timeline interleaving spans and scenario markers |
| `probe compare --baseline <s1> --current <s2> [--json]` | Compare baseline vs. current sessions for improvements and regressions |
| `probe query [--session <id\|latest>] [--method <pat>] [--json]` | Filtered symbol and invocation query |
| `probe export [--session <id\|latest>] [--format markdown\|json]` | Export full session report |
| `probe clean [--workspace <dir>] [--session <id>] [--all-workspaces] [--sessions] [--all] [--json]` | Preview (bare) or safely remove verified Probe.NET-owned workspaces/sessions |

Exit codes: `0` success, `1` runtime error, `2` usage/validation error, `3` compilation/build error.

---

## Solution Structure

```text
src/
  Probe.Core/        Plan schema & validator, glob matching, manifest, checksums, telemetry DTOs
  Probe.Runtime/     Zero-dependency injected runtime (net8.0): ProbeScope, AsyncLocal, JSONL channel writer
  Probe.Roslyn/      MSBuildWorkspace loader, eligibility analyzer, MethodProbeRewriter, verification
  Probe.Build/       Isolated workspace cloning, Probe.Runtime injection, dotnet build runner
  Probe.Collector/   Session store, JSONL reader, instrumented process launcher
  Probe.Analysis/    Call tree builder, interval-union exclusive time, percentiles, hotspots, exporters
  Probe.Cli/         Deterministic `probe` CLI

tests/
  Probe.Core.Tests/
  Probe.Roslyn.Tests/
  Probe.Runtime.Tests/
  Probe.IntegrationTests/

samples/
  Probe.Sample.Api/

schemas/
  instrumentation-plan.schema.json

docs/
  architecture.md
  instrumentation.md
  cli.md
  agent-workflow.md
  limitations.md
```

---

## Project Status & Roadmap

- **Phase 0 — Technical Feasibility**: Complete
- **Phase 1 — Working Vertical Slice**: Complete
- **Phase 2 — Dynamic Probe Control & Local Collector**: Complete (user-scoped named-pipe IPC, multi-process sessions, live probe toggling; disabled-probe overhead `25.7 ns/call` global off, `55.0 ns/call` selective off, `0 B` allocated)
- **Phase 3 — Fine-Grained Instrumentation**: Complete (`await`, `invocation`, `loop`, `branch`, `block`, `statement`, and `counter` probes with Roslyn `AnalyzeDataFlow` scope validation)
- **Phase 4 — Enterprise Application Support**: Complete (multi-project `Probe.Sample.Enterprise.sln`, Blazor Server code-behind diagnostics, W3C `Activity`/`ActivitySource` distributed HTTP tracing, Visual Studio F5 workflow)
- **Phase 5 — Advanced Diagnostics & Ecosystem**: Complete (`System.Runtime` EventListener diagnostics correlation, safe `value` probes, stdio MCP server `probe mcp`, Playwright browser-paint correlation, Release-mode `Probe.Benchmarks`, Razor/Hot Reload feasibility study; **46/46 automated tests passing**)

## Measured Overhead (`Release`, `.NET 10.0.16`, `win-x64`)

| Scenario | Mean (ns/call) | Alloc (B/call) | Dropped |
|---|---:|---:|---:|
| Original uninstrumented (1M calls) | 1.3 | 0.0 | 0 |
| Globally disabled probe (1M calls) | **15.2** | **0.0** | 0 |
| Selectively disabled probe (1M calls) | **36.9** | **0.0** | 0 |
| Enabled — JSONL writer (100k calls) | 1,036.9 | 673.2 | 0 |
| Enabled — JSONL + W3C Activity (100k calls) | 1,545.3 | 1,089.3 | 0 |
| Concurrent async (64 workers x 1k = 64k spans) | 1,099.3 | — | 0 |

See [docs/benchmarks.md](docs/benchmarks.md) for methodology and commands.

---

## Documentation

- [ARCHITECTURE.md](ARCHITECTURE.md) — High-level system architecture and component contracts
- [ROADMAP.md](ROADMAP.md) — Phased implementation plan
- [TASKS.md](TASKS.md) — Granular task checklist with acceptance criteria
- [DECISIONS.md](DECISIONS.md) — Architecture Decision Records (ADRs)
- [PROJECT_STATE.md](PROJECT_STATE.md) — Current implementation status for fast onboarding/resumption
- [docs/cli.md](docs/cli.md) — CLI reference and environment variables
- [docs/instrumentation.md](docs/instrumentation.md) — Roslyn rewriting rules and skipped constructs
- [docs/agent-workflow.md](docs/agent-workflow.md) — Iterative AI agent investigation walkthrough
- [docs/visual-studio.md](docs/visual-studio.md) — Visual Studio F5 debugging workflow (Workflow B)
- [docs/mcp.md](docs/mcp.md) — Model Context Protocol (MCP) server configuration and tools
- [docs/playwright.md](docs/playwright.md) — Playwright browser-paint correlation guide
- [docs/benchmarks.md](docs/benchmarks.md) — Release-mode measured performance overhead
- [docs/razor-and-hot-reload.md](docs/razor-and-hot-reload.md) — Technical notes on Razor `.g.cs` & Hot Reload
- [docs/limitations.md](docs/limitations.md) — Current scope boundaries and measurement semantics
