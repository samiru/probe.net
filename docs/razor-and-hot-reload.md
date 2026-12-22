# Technical Feasibility Notes: Razor-Generated Code & .NET Hot Reload

## 1. Razor-Generated C# Instrumentation (`.razor` -> `.g.cs`)

### How Razor Compilation Works in Modern .NET
In .NET 8–11, the Razor SDK runs as a **Roslyn Source Generator** (`Microsoft.CodeAnalysis.Razor.Compiler`) during compilation rather than emitting static `.g.cs` files on disk prior to MSBuild evaluation:
- Ordinary `MSBuildWorkspace` `Project.Documents` contains `.cs` and `.razor.cs` code-behind files, **not** `.razor` generated `BuildRenderTree` C# files.
- Generated Razor C# trees are accessible via `await project.GetSourceGeneratedDocumentsAsync()`, OR by building with `<EmitCompilerGeneratedFiles>true</EmitCompilerGeneratedFiles>`.

### Why Direct Rewriting of Razor `.g.cs` Is Risky
1. Generated `BuildRenderTree(RenderTreeBuilder __builder)` methods rely on sequential compile-time sequence numbers (`__builder.OpenElement(0, ...)`) and `#line` pragmas pointing back into `.razor` markup.
2. Rewriting source-generator outputs requires intercepting compilation *after* the Razor generator runs (replacing the generated tree in a custom compiler wrapper or disabling the generator and compiling rewritten `.g.cs` files), which can interfere with Razor SDK incremental builds and Hot Reload metadata updates.

### Recommended Strategy in Probe.NET
- **Primary path (implemented in Phase 4)**: Instrument `.razor.cs` code-behind files (`OnInitializedAsync`, `OnParametersSetAsync`, `OnAfterRenderAsync`, `ShouldRender`, event handlers, `StateHasChanged` call sites, and injected services) cleanly through standard Roslyn rewriting, combined with `BlazorDiagnosticsAnalyzer` and Playwright browser-paint correlation.
- **Future path for inline `@code { ... }` blocks**: Extract or rewrite only `@code { ... }` C# blocks inside `.razor` files using `Microsoft.AspNetCore.Razor.Language` syntax spans in the isolated workspace, leaving Razor markup and `BuildRenderTree` sequence numbers untouched.

---

## 2. .NET Hot Reload vs. Compiled-In Dynamic Probe Control

### Technical Constraints of Hot Reload for Instrumentation
- .NET Hot Reload (`MetadataUpdateHandler` / Edit-and-Continue deltas via `dotnet watch` or Visual Studio) applies IL deltas only for **rude-edit-free** changes:
  - Adding `try/catch/finally` around `async` state-machine methods or modifying closure/struct local layouts inside an active async method frequently triggers **rude edits** requiring a process restart anyway.
  - Attaching an external CLI directly to Visual Studio's private EnC delta session is unsupported across hosts.

### Probe.NET's Safer Alternative (Implemented in Phase 2)
Instead of relying on fragile IL hot-patching:
1. Compile a broad set of probes into the isolated development build once (`probe instrument` + `probe build`).
2. Keep probes disabled by default or toggle them dynamically over the user-scoped named pipe (`probe probes enable/disable/reset`, `probe collect pause/resume`).
3. Measured overhead of disabled probes is **15.2 ns/call** (globally paused) and **36.9 ns/call** (selectively muted) with **0 B allocated** — giving agents instant zero-restart iterative refinement without Hot Reload rude-edit failures.
