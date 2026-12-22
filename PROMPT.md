# Probe.NET — Agent-driven .NET runtime instrumentation toolkit

## Mission

Design and implement a standalone .NET diagnostic toolkit that
allows an AI coding agent to selectively instrument C# source
code, execute an instrumented application, collect structured
runtime measurements and iteratively investigate performance
bottlenecks.

The primary consumer of the toolkit is an AI coding agent
such as GitHub Copilot CLI.

The toolkit must also be usable directly by a human developer.

The primary target applications are:

- ASP.NET Core
- Blazor Server
- Blazor Web Apps
- REST APIs
- Background services
- Layered enterprise applications
- Applications using asynchronous C# extensively
- Applications using EF Core, Dapper and external service clients

The initial development environment is Windows, PowerShell,
Visual Studio and the .NET SDK.

Keep the architecture cross-platform where practical.

## Core concept

The AI agent acts as an autonomous performance investigator.

It must be able to:

1. Inspect a solution and its source code.
2. Identify interesting execution paths.
3. Form a performance hypothesis.
4. Select specific instrumentation points.
5. Generate a declarative instrumentation plan.
6. Apply instrumentation using Roslyn.
7. Build the instrumented application.
8. Execute or request execution of a scenario.
9. Collect structured runtime measurements.
10. Analyze the results.
11. Refine the instrumentation plan.
12. Repeat until the bottleneck is understood.
13. Produce an evidence-based performance report.

The toolkit itself must not depend on an LLM.

All functionality must be exposed through a deterministic CLI
with machine-readable input and output.

An MCP server can be implemented later as an additional
interface over the same application services.

## Architectural principles

- Keep the original application source code unchanged.
- Do not require permanent modifications to target projects.
- Do not require application developers to manually add
  instrumentation attributes.
- Support selective instrumentation.
- Support iterative instrumentation.
- Preserve application semantics.
- Minimize measurement overhead.
- Treat measurement overhead as measurable data.
- Support asynchronous execution and parallel operations.
- Maintain source-code provenance.
- Make all instrumentation reversible by discarding the
  generated build workspace.
- Separate instrumentation, collection and analysis.
- Do not require administrative privileges for normal usage.
- Do not upload source code or telemetry to external services.

## Technology

Use:

- C#
- A supported .NET LTS SDK
- Microsoft.CodeAnalysis.CSharp
- Microsoft.CodeAnalysis.Workspaces.MSBuild
- Microsoft.Build.Locator
- CSharpSyntaxRewriter
- SemanticModel
- System.Diagnostics.Stopwatch
- System.Diagnostics.Activity
- System.Diagnostics.ActivitySource
- System.Threading.AsyncLocal where appropriate
- System.Threading.Channels
- System.Text.Json
- System.CommandLine or an equivalent maintained CLI library
- xUnit

Use Roslyn semantic analysis when necessary.

Do not implement source transformations using regular
expressions or naive text replacement.

Do not rely on ordinary Roslyn source generators to modify
existing method bodies.

## Solution structure

Create a solution with the following logical components:

src/
  Probe.Cli/
  Probe.Core/
  Probe.Roslyn/
  Probe.Runtime/
  Probe.Collector/
  Probe.Analysis/
  Probe.Build/

tests/
  Probe.Core.Tests/
  Probe.Roslyn.Tests/
  Probe.Runtime.Tests/
  Probe.IntegrationTests/
  Probe.Benchmarks/

samples/
  Probe.Sample.Blazor/
  Probe.Sample.Api/

docs/
  architecture.md
  instrumentation.md
  cli.md
  agent-workflow.md
  limitations.md

Provide clear separation of responsibilities.

Avoid unnecessary abstractions and dependencies.

## Instrumentation model

The AI agent must be able to specify instrumentation targets
using a JSON plan.

Support selectors based on:

- Solution
- Project
- Assembly
- Namespace
- Type
- Method
- Fully qualified method signature
- Source file
- Source line range
- Syntax node kind
- Stable probe identifier

Support include and exclude rules.

Support previewing the instrumentation plan before applying it.

Resolve overloaded methods using symbol identities.

Detect stale plans using source checksums.

Example:

```json
{
  "version": 1,
  "session": "investigate-event-loading",
  "solution": "Patu.sln",
  "targets": [
    {
      "project": "Patu.Web",
      "type": "Patu.Components.Tapahtumat",
      "method": "OnParametersSetAsync",
      "probes": [
        "method",
        "await",
        "statement"
      ]
    },
    {
      "project": "Patu.Services",
      "type": "Patu.Services.TapahtumaService",
      "method": "GetTapahtumatAsync",
      "probes": [
        "method",
        "await",
        "invocation"
      ]
    },
    {
      "file": "Services/HttpCacheService.cs",
      "lines": {
        "start": 140,
        "end": 185
      },
      "probes": [
        "block",
        "branch",
        "invocation"
      ]
    }
  ],
  "exclude": [
    "*.Tests",
    "*.Designer.cs"
  ],
  "options": {
    "captureArguments": false,
    "captureReturnValues": false,
    "captureExceptions": true,
    "captureAllocations": false,
    "captureThreadId": true,
    "captureTimestamp": true
  }
}
```

This is an illustrative schema.

Design and document the final schema using JSON Schema.

## Probe types

Implement instrumentation incrementally.

### Method probe

Measure:

- Entry timestamp
- Exit timestamp
- Elapsed wall-clock time
- Invocation count
- Parent invocation
- Nested invocations
- Exception status
- Cancellation status
- Source location

Support:

- Synchronous methods
- Async Task methods
- Async Task<T> methods
- ValueTask methods
- ValueTask<T> methods

Initially skip unsupported constructs and report them explicitly.

### Await probe

Measure the elapsed time surrounding individual await
expressions.

Example original code:

```csharp
var asia = await GetAsiaAsync(id);
var dokumentit = await GetDokumentitAsync(id);
```

The result must allow the agent to determine independently
how long each operation took.

Preserve:

- ConfigureAwait semantics
- Cancellation handling
- Exception behavior
- Evaluation order
- Synchronization context
- ValueTask consumption rules

Distinguish elapsed await-expression time from actual
asynchronous suspension time.

Do not claim to measure suspension or CPU time unless
independent evidence supports it.

### Invocation probe

Measure selected method invocations, including synchronous
calls inside larger methods.

Support identifying expensive operations such as:

- Serialization
- Deserialization
- Mapping
- LINQ materialization
- Cache access
- External service calls
- Business rule evaluation

Avoid unnecessary delegate creation and closure allocations.

### Block probe

Allow measurement of a selected source-code block.

For example, the agent must be able to instrument a group
of statements inside an existing method.

Validate scope, variable lifetime and control flow before
introducing new blocks.

### Statement probe

Measure selected statements.

Support recording execution counts and elapsed time.

Do not instrument every statement by default.

### Loop probe

Measure:

- Total loop duration
- Iteration count
- Average iteration duration
- Maximum iteration duration when enabled
- Sampled iteration durations

Support:

- foreach
- for
- while
- do-while

Avoid producing one event per iteration by default.

### Branch probe

Measure execution frequency and optionally elapsed time for:

- if
- else
- switch cases
- conditional branches

Allow the agent to investigate unexpected execution paths.

### Counter probe

Allow explicit counters for selected locations.

Examples:

- Cache hit
- Cache miss
- Component initialization
- Component rendering
- Duplicate service calls
- Retry attempts

### Value probe

Implement later as an explicitly enabled feature.

Support safe collection of:

- Collection counts
- String lengths
- Boolean conditions
- Numeric values
- Null checks

Never evaluate arbitrary user-supplied C# expressions.

Never invoke property getters merely for telemetry unless
explicitly approved and known to be safe.

Do not enumerate IEnumerable instances for measurement.

## Roslyn transformation

Implement instrumentation using CSharpSyntaxRewriter combined
with semantic analysis.

Prefer simple, semantics-preserving transformations.

For example:

Original:

```csharp
public async Task<Result> LoadAsync(int id)
{
    var data = await repository.GetAsync(id);
    return mapper.Map(data);
}
```

Illustrative instrumented version:

```csharp
public async Task<Result> LoadAsync(int id)
{
    using var __probe_method_001 =
        global::Probe.Runtime.ProbeScope.Enter("method-001");

    var data = await repository.GetAsync(id);
    return mapper.Map(data);
}
```

For deeper instrumentation, generate additional probe scopes
or equivalent safe transformations around selected operations.

Use unique generated identifiers.

Do not alter public method signatures.

Do not change variable visibility.

Do not introduce extra evaluation of expressions.

Do not consume ValueTask more than once.

Do not accidentally change exception propagation.

Do not introduce additional synchronization-context changes.

Do not introduce extra async state machines unless explicitly
required and documented.

Preserve nullable context, compiler directives and trivia
where practical.

Preserve original source mappings using suitable line
directives and PDB generation.

Handle expression-bodied methods where safe.

Explicitly detect and report unsupported constructs, including
where applicable:

- Iterator methods
- Async iterators
- ref returns
- ref structs
- unsafe code
- expression trees
- complex control flow
- goto
- yield
- async void
- compiler-generated methods

Never silently instrument unsupported constructs incorrectly.

Prefer skipping an unsafe transformation over producing
incorrect measurements or changing program behavior.

After rewriting, compile the transformed project and report
new diagnostics.

## Build isolation

Design an isolated build mechanism.

The preferred workflow is:

1. Load the original solution using MSBuildWorkspace.
2. Resolve projects and compilation settings.
3. Create an isolated build workspace.
4. Generate instrumented source files.
5. Inject the Probe.Runtime reference into the isolated build.
6. Build using the original SDK and relevant MSBuild settings.
7. Generate an instrumented executable and debugging symbols.
8. Allow execution from the CLI or Visual Studio.

The original Git working tree must remain unchanged.

Respect existing uncommitted changes when reading source.

Do not use destructive Git operations to restore files.

Do not use git reset, git clean or git checkout to remove
instrumentation.

Account for:

- Directory.Build.props
- Directory.Build.targets
- Directory.Packages.props
- global.json
- NuGet.config
- Project references
- Linked source files
- Razor SDK
- Source generators
- Conditional compilation
- Multiple target frameworks
- Existing build targets
- Application configuration

Generated files must be disposable.

Support rebuilding an existing instrumentation workspace
after a plan has changed.

Detect stale build artifacts.

Provide clear errors when isolation cannot be guaranteed.

## Visual Studio integration

Support the following workflows.

### Workflow A: CLI controlled

The agent builds and launches the instrumented application.

### Workflow B: Visual Studio debugging

The agent prepares an isolated instrumented solution.

The developer opens the generated solution in Visual Studio
and starts debugging using F5.

The agent collects measurements from the instrumented process.

### Workflow C: Existing instrumented process

The application is already running with Probe.Runtime and
previously inserted probes.

The CLI connects to the process and enables or disables
existing instrumentation points dynamically.

Do not claim that a SyntaxRewriter can insert new code into
an already running process without recompilation.

Clearly distinguish:

- Inserting new instrumentation
- Enabling an existing probe
- Disabling an existing probe
- Attaching a telemetry collector
- Restarting an application
- Rebuilding an application

Investigate Hot Reload support only as a later feature.

## Runtime architecture

Implement a lightweight instrumentation runtime.

Requirements:

- Thread-safe
- Async-aware
- Reentrancy-safe
- Low-overhead when disabled
- Non-blocking telemetry production
- Bounded memory usage
- No synchronous file I/O on application execution paths
- Configurable event sampling
- Explicit accounting for dropped events
- Graceful shutdown
- Fail-safe behavior when the collector is unavailable

Use monotonic timestamps for duration calculations.

Use UTC timestamps for cross-process correlation.

Each runtime event should support:

- SessionId
- ProcessId
- TraceId
- SpanId
- ParentSpanId
- InvocationId
- ProbeId
- EventType
- StartTimestamp
- Duration
- ThreadId
- SourceFile
- SourceLine
- MethodIdentity
- Outcome

Store static metadata in a separate probe manifest where
possible to reduce telemetry volume.

Support nested scopes using appropriate ambient context.

Handle parallel asynchronous branches correctly.

Do not assume that execution resumes on the original thread.

Do not assume that child operations execute sequentially.

Ensure instrumentation failures do not cause application
failures.

## Runtime probe control

Support dynamic activation and deactivation of probes that
have already been inserted into the application.

Example proposed commands:

```powershell
probe probes list --session current

probe probes enable --id p-001

probe probes disable --id p-001

probe probes enable --method "*GetAsiaAsync*"

probe probes enable --namespace "Patu.Services.*"

probe probes reset
```

The runtime should allow a broad set of probes to be
compiled into a development build while only a small subset
is actively collecting measurements.

Document the overhead of disabled probes.

This capability is essential for iterative AI-driven
performance investigation without unnecessary application
restarts.

## Collection

Provide a local telemetry collector.

Use an appropriate local IPC mechanism such as named pipes
with user-scoped access controls.

Support multiple processes per investigation session.

Support:

- Start recording
- Stop recording
- Pause recording
- Resume recording
- Clear measurements
- Mark scenario boundaries
- List active processes
- Export session
- Query session

Use JSONL as an initial portable storage format.

Consider SQLite for indexed querying if measurements become
large.

The agent must be able to retrieve filtered data instead
of loading the entire session into its context window.

## Distributed tracing

Support correlation across multiple .NET applications using
standard Activity and W3C trace context mechanisms.

Integrate with existing OpenTelemetry instrumentation
where available.

Support investigations spanning:

- Blazor component
- Application service
- HTTP client
- API controller
- Domain service
- Repository
- Database operation

Do not claim visibility into remote systems unless telemetry
from those systems is available.

Avoid introducing internal diagnostic metadata into
outgoing requests to untrusted external services.

## Blazor-specific support

Support selective instrumentation of:

- OnInitialized
- OnInitializedAsync
- OnParametersSet
- OnParametersSetAsync
- OnAfterRender
- OnAfterRenderAsync
- ShouldRender
- Event handlers
- Component service calls
- StateHasChanged call sites where practical

Allow detection of:

- Repeated initialization
- Repeated parameter processing
- Duplicate data loading
- Excessive render requests
- Unnecessary service calls
- Sequential asynchronous operations
- Expensive data transformations

Start with ordinary C# code-behind files.

Investigate Razor-generated C# instrumentation separately.

Do not assume that a normal MSBuildWorkspace document
contains all generated Razor code.

Distinguish render requests, server-side render processing
and actual browser paint completion.

Provide integration points for Playwright measurements.

## Analysis engine

Calculate, where supported by the available data:

- Invocation count
- Total elapsed duration
- Minimum duration
- Maximum duration
- Mean duration
- Median duration
- P90
- P95
- P99
- Inclusive duration
- Exclusive elapsed duration
- Nested invocation tree
- Execution timeline
- Parallel execution overlap
- Repeated calls
- Exception frequency
- Cancellation frequency

For asynchronous operations, calculate exclusive elapsed
time using the union of child execution intervals within
the parent interval.

Do not simply subtract the sum of child durations.

Do not label exclusive elapsed time as CPU time.

Report incomplete traces, missing events and uncertainty.

Support optional correlation with EventPipe and runtime
diagnostics for:

- CPU sampling
- Garbage collection
- Allocation sampling
- Lock contention
- Thread pool behavior
- Exceptions

Keep observed measurements separate from inferred causes.

## CLI design

Implement a CLI named `probe`.

Example proposed commands:

```powershell
probe inspect MySolution.sln --json

probe symbols --project MyProject --json

probe plan validate plan.json

probe plan preview plan.json

probe instrument plan.json

probe build

probe run

probe collect start

probe collect stop

probe sessions list

probe analyze --session latest --json

probe tree --session latest --depth 8

probe hotspots --session latest --top 20

probe timeline --session latest

probe query --method "GetAsiaAsync"

probe compare --baseline session-1 --current session-2

probe export --format markdown

probe clean
```

All commands should provide:

- Stable exit codes
- Structured JSON output when requested
- Human-readable output by default
- Actionable diagnostic messages
- Support for non-interactive execution

Ensure stdout remains valid JSON when machine-readable
output is selected.

Send diagnostic logging to stderr.

## Agent-oriented output

Design the output specifically for consumption by LLMs.

Example:

```json
{
  "session": "s-001",
  "scenario": "Open event history",
  "durationMs": 3240,
  "hotspots": [
    {
      "symbol": "TapahtumaService.LoadAsync",
      "durationMs": 2980,
      "calls": 1,
      "file": "Services/TapahtumaService.cs",
      "line": 142,
      "unexplainedElapsedMs": 1720,
      "availableProbeTypes": [
        "await",
        "statement",
        "invocation"
      ]
    }
  ],
  "quality": {
    "droppedEvents": 0,
    "incompleteSpans": 0
  }
}
```

Support progressive disclosure.

An agent should first obtain a compact summary and then
request additional information for specific methods and
execution paths.

Never require an agent to read an entire raw trace.

## Investigation workflow

Document an example iterative investigation.

### Iteration 1

Instrument public application service methods and relevant
component lifecycle methods.

Measure the scenario.

Identify the slowest execution paths.

### Iteration 2

Instrument individual await expressions and selected
invocations inside the slowest methods.

Repeat the scenario.

Identify unexplained elapsed time.

### Iteration 3

Instrument selected statements, loops and branches.

Investigate repeated calls, expensive transformations,
cache misses and unnecessary work.

### Iteration 4

Form a specific optimization hypothesis.

Record baseline measurements.

Leave application changes to the developer or an explicitly
authorized coding agent.

### Iteration 5

Repeat the same scenario after an optimization.

Compare measurements and report the observed improvement
and any regressions.

## Privacy and security

The toolkit targets enterprise applications that may
process sensitive information.

Default behavior:

- Do not capture argument values.
- Do not capture return values.
- Do not capture HTTP bodies.
- Do not capture authorization headers.
- Do not capture cookies.
- Do not capture SQL parameter values.
- Do not capture connection strings.
- Do not capture exception messages by default.
- Do not serialize arbitrary application objects.
- Store measurements locally.
- Restrict collector access to the current user.
- Provide configurable retention and cleanup.

Instrument only explicitly selected target projects.

## Testing

Create automated tests for source transformations and
runtime behavior.

At minimum, test:

- Regular methods
- Async methods
- Nested async methods
- Parallel Task.WhenAll operations
- ConfigureAwait(false)
- Task cancellation
- Exceptions
- Early returns
- Recursion
- Generic methods
- Overloaded methods
- Nested loops
- Empty methods
- Existing using declarations
- Nullable reference types
- Conditional compilation
- Expression-bodied methods
- Unsupported constructs
- Disabled instrumentation
- Collector disconnection
- Buffer overflow
- Duplicate instrumentation prevention

Where possible, compile and execute both the original and
instrumented versions and compare observable behavior.

Create a sample application with deliberately introduced
performance problems:

- Sequential independent API calls
- Repeated service calls
- Artificial asynchronous delays
- Expensive CPU-bound computation
- Repeated LINQ enumeration
- Cache misses
- Repeated Blazor lifecycle execution

The toolkit must be able to identify these problems.

Include performance benchmarks for:

- Original application
- Instrumented application with probes disabled
- Instrumented application with probes enabled
- High-frequency method invocation
- Large numbers of concurrent operations

Publish measured overhead.

Do not invent performance results.

## Implementation phases

### Phase 0 — Technical feasibility

Validate the proposed architecture.

Create small executable experiments for:

- Roslyn solution loading
- Method rewriting
- Isolated compilation
- Async scope correlation
- Visual Studio debugging of generated source

Document risks, limitations and architectural decisions.

### Phase 1 — Working vertical slice

Deliver a working end-to-end implementation supporting:

- CLI
- JSON instrumentation plan
- C# project loading
- Selective method instrumentation
- Async method duration measurement
- Isolated build
- JSONL telemetry
- Basic call tree
- Basic hotspot report
- Automated integration tests

The first milestone must produce real runtime measurements
from a sample application.

### Phase 2 — Dynamic probe control

Implement:

- Runtime collector
- Local IPC
- Dynamic probe activation
- Session management
- Scenario boundaries
- Filtered queries

### Phase 3 — Fine-grained instrumentation

Implement:

- Await probes
- Invocation probes
- Block probes
- Statement probes
- Loop probes
- Branch probes

Prioritize correctness over coverage.

### Phase 4 — Enterprise application support

Implement:

- Multi-project solutions
- ASP.NET Core
- Blazor code-behind
- Distributed tracing
- OpenTelemetry integration
- Visual Studio workflow

### Phase 5 — Advanced diagnostics

Investigate:

- EventPipe integration
- CPU and allocation profiling
- Razor-generated code instrumentation
- Hot Reload
- MCP server
- Playwright integration
- Graph-based static analysis integration

## Acceptance criteria

The following scenario must eventually work:

1. A developer opens an existing Blazor solution.
2. An AI agent inspects the solution.
3. The agent generates an instrumentation plan.
4. Probe.NET creates an isolated instrumented build.
5. The developer launches the application in Visual Studio.
6. The agent starts recording.
7. The developer performs a UI operation.
8. The agent stops recording.
9. The agent retrieves the measured execution tree.
10. The agent identifies unexplained elapsed time.
11. The agent enables more detailed existing probes or
    generates a refined instrumentation plan.
12. The scenario is repeated.
13. The agent identifies the relevant source-code locations.
14. The original source tree remains unchanged.

## Development instructions

Start by inspecting the available development environment.

Create ARCHITECTURE.md, ROADMAP.md and TASKS.md.

Document important architectural decisions and assumptions.

Then implement Phase 0 and Phase 1.

Do not stop after producing a design document.

Build and run the implementation.

Execute tests.

Fix discovered problems.

Keep the implementation focused on a working vertical slice.

Do not implement all advanced features before the basic
instrumentation pipeline is proven.

At the end of each implementation step, summarize:

- What was implemented
- What was tested
- What was learned
- Known limitations
- Recommended next steps

Maintain TASKS.md as implementation progresses.


## Execution strategy

Implement this project incrementally.

Before implementing a phase:

1. Read the architecture and existing implementation.
2. Break the phase into small, independently testable tasks.
3. Define acceptance criteria for each task.
4. Identify technical uncertainties.
5. Update TASKS.md.

For each task:

1. Implement only the selected task.
2. Build the solution.
3. Run all relevant tests.
4. Verify the acceptance criteria.
5. Review the implementation for unintended behavior.
6. Update TASKS.md.
7. Continue to the next task.

Do not simplify requirements merely to make tests pass.

Do not silently remove functionality.

Do not replace working implementations with placeholders.

When encountering a difficult architectural problem:

- Document the problem in DECISIONS.md.
- Describe alternative solutions.
- Explain their trade-offs.
- Identify the safest implementation.
- Continue independent work where possible.

Maintain a concise PROJECT_STATE.md containing:

- Current architecture
- Completed functionality
- Current implementation phase
- Known limitations
- Outstanding technical problems
- Recommended next task
- Build and test commands

The project must remain understandable and resumable
by another coding agent at any time.

Prioritize correctness, maintainability and measured
behavior over implementation speed.