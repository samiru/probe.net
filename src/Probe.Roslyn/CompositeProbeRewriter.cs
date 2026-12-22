using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Probe.Core.Manifest;
using Probe.Core.Planning;

namespace Probe.Roslyn;

public sealed class MethodInstrumentationSpec
{
    public required MethodDeclarationSyntax Method { get; init; }
    public required IMethodSymbol Symbol { get; init; }
    public required string ProjectName { get; init; }
    public required string AssemblyName { get; init; }
    public required string Namespace { get; init; }
    public required string FullTypeName { get; init; }
    public required string ShortTypeName { get; init; }
    public required string Signature { get; init; }
    public required string FilePath { get; init; }
    public required string RelativeFilePath { get; init; }
    public required string FileSha256 { get; init; }
    public required List<string> AvailableProbeTypes { get; init; }

    /// <summary>
    /// Maps requested probe kind -> list of optional LineRanges (null entry means entire method).
    /// </summary>
    public Dictionary<string, List<LineRange?>> RequestedKinds { get; } = new(StringComparer.OrdinalIgnoreCase);

    public string? ExplicitMethodProbeId { get; set; }

    public void AddRequest(string probeKind, LineRange? lines, string? explicitProbeId = null)
    {
        if (!RequestedKinds.TryGetValue(probeKind, out var list))
        {
            list = [];
            RequestedKinds[probeKind] = list;
        }

        if (!list.Any(r => r is null))
        {
            if (lines is null)
            {
                list.Clear();
                list.Add(null);
            }
            else
            {
                list.Add(lines);
            }
        }

        if (probeKind.Equals(ProbeKindNames.Method, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(explicitProbeId) &&
            string.IsNullOrWhiteSpace(ExplicitMethodProbeId))
        {
            ExplicitMethodProbeId = explicitProbeId;
        }
    }

    public bool WantsKind(string kind) => RequestedKinds.ContainsKey(kind);

    public bool MatchesLine(string kind, int startLine, int endLine)
    {
        if (!RequestedKinds.TryGetValue(kind, out var ranges))
        {
            return false;
        }

        foreach (var range in ranges)
        {
            if (range is null)
            {
                return true;
            }

            if (startLine <= range.End && endLine >= range.Start)
            {
                return true;
            }
        }

        return false;
    }

    public IEnumerable<LineRange> GetExplicitLineRanges(string kind)
    {
        if (!RequestedKinds.TryGetValue(kind, out var ranges))
        {
            return [];
        }

        return ranges.Where(r => r is not null).Select(r => r!);
    }
}

/// <summary>
/// Semantics-preserving Roslyn rewriter supporting Phase 1 method probes and Phase 3
/// fine-grained probes (await, invocation, loop, branch, block, statement, counter).
/// Prioritizes correctness over coverage: unsafe or ambiguous constructs are skipped and reported.
/// </summary>
public sealed class CompositeProbeRewriter : CSharpSyntaxRewriter
{
    private static readonly SymbolDisplayFormat FullyQualifiedTypeWithNullable =
        SymbolDisplayFormat.FullyQualifiedFormat.WithMiscellaneousOptions(
            SymbolDisplayMiscellaneousOptions.UseSpecialTypes |
            SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    private readonly SemanticModel _semanticModel;
    private readonly IReadOnlyDictionary<MethodDeclarationSyntax, MethodInstrumentationSpec> _targets;
    private readonly ProbeManifest _manifest;
    private readonly Func<string?, string> _allocateProbeId;

    private int _varSequence;

    public CompositeProbeRewriter(
        SemanticModel semanticModel,
        IReadOnlyDictionary<MethodDeclarationSyntax, MethodInstrumentationSpec> targets,
        ProbeManifest manifest,
        Func<string?, string> allocateProbeId)
    {
        _semanticModel = semanticModel;
        _targets = targets;
        _manifest = manifest;
        _allocateProbeId = allocateProbeId;
    }

    public int RewrittenMethodCount { get; private set; }
    public int InsertedProbeCount { get; private set; }

    public override SyntaxNode? VisitMethodDeclaration(MethodDeclarationSyntax node)
    {
        if (!_targets.TryGetValue(node, out var spec))
        {
            return base.VisitMethodDeclaration(node);
        }

        var existingIdentifiers = CollectIdentifiers(node);
        var hasFineGrained = spec.RequestedKinds.Keys.Any(k => !k.Equals(ProbeKindNames.Method, StringComparison.OrdinalIgnoreCase));
        var wantsMethod = spec.WantsKind(ProbeKindNames.Method);
        var wantsCounter = spec.WantsKind(ProbeKindNames.Counter);
        var wantsValue = spec.WantsKind(ProbeKindNames.Value);

        BlockSyntax? workingBody = node.Body;
        var convertedFromExpressionBody = false;
        int originalBodyStartLine;
        int originalCloseBraceLine;

        if (workingBody is not null)
        {
            var firstStmt = workingBody.Statements.FirstOrDefault();
            originalBodyStartLine = firstStmt is not null
                ? firstStmt.GetLocation().GetLineSpan().StartLinePosition.Line + 1
                : workingBody.OpenBraceToken.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            originalCloseBraceLine = workingBody.CloseBraceToken.GetLocation().GetLineSpan().StartLinePosition.Line + 1;

            if (hasFineGrained)
            {
                workingBody = RewriteBlockStatements(workingBody, spec, existingIdentifiers);
            }
        }
        else if (node.ExpressionBody is not null)
        {
            var expr = node.ExpressionBody.Expression;
            originalBodyStartLine = expr.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            originalCloseBraceLine = node.SemicolonToken.GetLocation().GetLineSpan().EndLinePosition.Line + 1;

            if (!wantsMethod && !wantsCounter)
            {
                // Fine-grained probes on expression-bodied methods require a block; skip safely unless method/counter is requested.
                if (hasFineGrained)
                {
                    AddSkipped(spec, originalBodyStartLine, "ExpressionBodiedFineGrainedUnsupported",
                        "Fine-grained inner probes on expression-bodied methods require a block body; use 'method' probe or convert to block body.");
                }
                return base.VisitMethodDeclaration(node);
            }

            var isVoidLike = spec.Symbol.ReturnsVoid ||
                             (spec.Symbol.IsAsync && MethodEligibilityAnalyzer.IsNonGenericTaskOrValueTask(spec.Symbol.ReturnType));

            StatementSyntax innerStatement = isVoidLike
                ? SyntaxFactory.ExpressionStatement(expr.WithoutTrivia())
                    .WithLeadingTrivia(SyntaxFactory.Whitespace("        "))
                    .WithTrailingTrivia(SyntaxFactory.CarriageReturnLineFeed)
                : SyntaxFactory.ReturnStatement(
                        SyntaxFactory.Token(SyntaxKind.ReturnKeyword).WithTrailingTrivia(SyntaxFactory.Space),
                        expr.WithoutTrivia(),
                        SyntaxFactory.Token(SyntaxKind.SemicolonToken))
                    .WithLeadingTrivia(SyntaxFactory.Whitespace("        "))
                    .WithTrailingTrivia(SyntaxFactory.CarriageReturnLineFeed);

            workingBody = SyntaxFactory.Block(innerStatement);
            convertedFromExpressionBody = true;
        }
        else
        {
            return base.VisitMethodDeclaration(node);
        }

        // Handle opt-in safe value probes on method parameters (strictly safe metadata:
        // numeric values, booleans, string?.Length, array/ICollection Count, null checks — never enumerates IEnumerable)
        if (wantsValue)
        {
            var valueStmts = BuildSafeParameterValueProbes(spec, originalBodyStartLine);
            if (valueStmts.Count > 0)
            {
                workingBody = workingBody.WithStatements(workingBody.Statements.InsertRange(0, valueStmts));
            }
        }

        // Handle method-entry counter probe (when counter has no explicit line range)
        if (wantsCounter && !spec.GetExplicitLineRanges(ProbeKindNames.Counter).Any())
        {
            var counterMeta = RegisterProbe(spec, ProbeKindNames.Counter, originalBodyStartLine, originalBodyStartLine,
                $"{spec.ShortTypeName}.{spec.Symbol.Name} [counter @L{originalBodyStartLine}]", "method-entry");
            var counterStmt = CreateCounterStatement(counterMeta.ProbeId);
            workingBody = workingBody.WithStatements(workingBody.Statements.Insert(0, counterStmt));
            InsertedProbeCount++;
        }

        if (wantsMethod)
        {
            var lineSpan = node.GetLocation().GetLineSpan();
            var methodMeta = RegisterProbe(
                spec,
                ProbeKindNames.Method,
                lineSpan.StartLinePosition.Line + 1,
                lineSpan.EndLinePosition.Line + 1,
                $"{spec.ShortTypeName}.{spec.Symbol.Name}",
                detail: null,
                explicitProbeId: spec.ExplicitMethodProbeId);

            workingBody = WrapMethodBody(
                workingBody,
                methodMeta.ProbeId,
                spec.FilePath,
                originalBodyStartLine,
                originalCloseBraceLine,
                convertedFromExpressionBody,
                node.GetTrailingTrivia(),
                existingIdentifiers);
            InsertedProbeCount++;
        }

        RewrittenMethodCount++;

        return node
            .WithBody(workingBody)
            .WithExpressionBody(null)
            .WithSemicolonToken(default);
    }

    private BlockSyntax RewriteBlockStatements(
        BlockSyntax originalBlock,
        MethodInstrumentationSpec spec,
        HashSet<string> existingIdentifiers)
    {
        var originalStmts = originalBlock.Statements;
        if (originalStmts.Count == 0)
        {
            return originalBlock;
        }

        // First, check if any explicit line-range "block" probe covers a contiguous slice of statements in this block
        var blockSlices = new List<(int StartIdx, int EndIdx, LineRange Range)>();
        if (spec.WantsKind(ProbeKindNames.Block))
        {
            foreach (var range in spec.GetExplicitLineRanges(ProbeKindNames.Block))
            {
                var firstIdx = -1;
                var lastIdx = -1;
                for (var i = 0; i < originalStmts.Count; i++)
                {
                    var span = originalStmts[i].GetLocation().GetLineSpan();
                    var sLine = span.StartLinePosition.Line + 1;
                    var eLine = span.EndLinePosition.Line + 1;
                    if (sLine >= range.Start && eLine <= range.End)
                    {
                        if (firstIdx == -1) firstIdx = i;
                        lastIdx = i;
                    }
                }

                if (firstIdx != -1 && lastIdx >= firstIdx &&
                    !blockSlices.Any(s => firstIdx <= s.EndIdx && lastIdx >= s.StartIdx))
                {
                    if (ValidateBlockSliceSafety(originalStmts, firstIdx, lastIdx, spec, range))
                    {
                        blockSlices.Add((firstIdx, lastIdx, range));
                    }
                }
            }
        }

        var sliceStartMap = blockSlices.ToDictionary(s => s.StartIdx);
        var resultStmts = new List<StatementSyntax>(originalStmts.Count + 4);

        for (var i = 0; i < originalStmts.Count; i++)
        {
            if (sliceStartMap.TryGetValue(i, out var slice))
            {
                var sliceRewritten = new List<StatementSyntax>();
                for (var j = slice.StartIdx; j <= slice.EndIdx; j++)
                {
                    sliceRewritten.AddRange(RewriteStatement(originalStmts[j], spec, existingIdentifiers));
                }

                var firstSpan = originalStmts[slice.StartIdx].GetLocation().GetLineSpan();
                var lastSpan = originalStmts[slice.EndIdx].GetLocation().GetLineSpan();
                var startLine = firstSpan.StartLinePosition.Line + 1;
                var endLine = lastSpan.EndLinePosition.Line + 1;

                var blockMeta = RegisterProbe(spec, ProbeKindNames.Block, startLine, endLine,
                    $"{spec.ShortTypeName}.{spec.Symbol.Name} [block L{startLine}-L{endLine}]",
                    $"lines:{startLine}-{endLine}");

                var wrappedSlice = WrapStatementsInProbeScope(
                    sliceRewritten,
                    blockMeta.ProbeId,
                    ProbeKindNames.Block,
                    existingIdentifiers);
                InsertedProbeCount++;
                resultStmts.Add(wrappedSlice);

                i = slice.EndIdx;
                continue;
            }

            resultStmts.AddRange(RewriteStatement(originalStmts[i], spec, existingIdentifiers));
        }

        return originalBlock.WithStatements(SyntaxFactory.List(resultStmts));
    }

    private IReadOnlyList<StatementSyntax> RewriteStatement(
        StatementSyntax stmt,
        MethodInstrumentationSpec spec,
        HashSet<string> existingIdentifiers)
    {
        var lineSpan = stmt.GetLocation().GetLineSpan();
        var startLine = lineSpan.StartLinePosition.Line + 1;
        var endLine = lineSpan.EndLinePosition.Line + 1;

        // Do not descend into local functions
        if (stmt is LocalFunctionStatementSyntax)
        {
            return [stmt];
        }

        // Nested explicit block
        if (stmt is BlockSyntax nestedBlock)
        {
            var rewrittenNested = RewriteBlockStatements(nestedBlock, spec, existingIdentifiers);
            if (spec.WantsKind(ProbeKindNames.Block) &&
                !spec.GetExplicitLineRanges(ProbeKindNames.Block).Any() &&
                spec.MatchesLine(ProbeKindNames.Block, startLine, endLine) &&
                !ContainsDirectGotoOrLabel(nestedBlock))
            {
                var meta = RegisterProbe(spec, ProbeKindNames.Block, startLine, endLine,
                    $"{spec.ShortTypeName}.{spec.Symbol.Name} [block @L{startLine}]", "nested-block");
                InsertedProbeCount++;
                return [WrapStatementsInProbeScope(rewrittenNested.Statements, meta.ProbeId, ProbeKindNames.Block, existingIdentifiers)];
            }
            return [rewrittenNested];
        }

        // 1. Loops (for, foreach, while, do-while)
        if (stmt is ForStatementSyntax or ForEachStatementSyntax or WhileStatementSyntax or DoStatementSyntax)
        {
            return [RewriteLoopStatement(stmt, spec, startLine, endLine, existingIdentifiers)];
        }

        // 2. Branches (if / else, switch)
        if (stmt is IfStatementSyntax ifStmt)
        {
            return [RewriteIfStatement(ifStmt, spec, existingIdentifiers)];
        }

        if (stmt is SwitchStatementSyntax switchStmt)
        {
            return [RewriteSwitchStatement(switchStmt, spec, existingIdentifiers)];
        }

        // Recurse into try / using / lock blocks cleanly so inner awaits/invocations/loops/branches are instrumented
        if (stmt is TryStatementSyntax tryStmt)
        {
            return [RewriteTryStatement(tryStmt, spec, existingIdentifiers)];
        }

        if (stmt is UsingStatementSyntax usingStmt)
        {
            var inner = RewriteEmbeddedStatement(usingStmt.Statement, spec, existingIdentifiers);
            return [usingStmt.WithStatement(inner)];
        }

        if (stmt is LockStatementSyntax lockStmt)
        {
            var inner = RewriteEmbeddedStatement(lockStmt.Statement, spec, existingIdentifiers);
            return [lockStmt.WithStatement(inner)];
        }

        // Optional line-scoped counter probe before matched statement
        List<StatementSyntax>? prefixCounters = null;
        if (spec.WantsKind(ProbeKindNames.Counter) &&
            spec.GetExplicitLineRanges(ProbeKindNames.Counter).Any() &&
            spec.MatchesLine(ProbeKindNames.Counter, startLine, endLine))
        {
            var counterMeta = RegisterProbe(spec, ProbeKindNames.Counter, startLine, endLine,
                $"{spec.ShortTypeName}.{spec.Symbol.Name} [counter @L{startLine}]", TruncateDetail(stmt.ToString()));
            prefixCounters = [CreateCounterStatement(counterMeta.ProbeId)];
            InsertedProbeCount++;
        }

        // 3. Await probe (highest priority for statements containing a direct await)
        var directAwaits = FindDirectNodes<AwaitExpressionSyntax>(stmt).ToList();
        if (directAwaits.Count > 0 && spec.WantsKind(ProbeKindNames.Await) && spec.MatchesLine(ProbeKindNames.Await, startLine, endLine))
        {
            var rewrittenAwait = TryRewriteAwaitStatement(stmt, directAwaits, spec, startLine, endLine, existingIdentifiers);
            return PrependCounters(prefixCounters, rewrittenAwait ?? [stmt]);
        }

        // 4. Invocation probe (direct synchronous/non-awaited invocation)
        if (directAwaits.Count == 0 && spec.WantsKind(ProbeKindNames.Invocation) && spec.MatchesLine(ProbeKindNames.Invocation, startLine, endLine))
        {
            var directInvocations = FindDirectNodes<InvocationExpressionSyntax>(stmt)
                .Where(inv => !IsProbeRuntimeOrNameof(inv))
                .ToList();
            if (directInvocations.Count > 0)
            {
                var rewrittenInv = TryRewriteInvocationStatement(stmt, directInvocations, spec, startLine, endLine, existingIdentifiers);
                if (rewrittenInv is not null)
                {
                    return PrependCounters(prefixCounters, rewrittenInv);
                }
            }
        }

        // 5. Statement probe (explicitly requested)
        if (spec.WantsKind(ProbeKindNames.Statement) && spec.MatchesLine(ProbeKindNames.Statement, startLine, endLine))
        {
            var rewrittenStmt = TryRewriteGenericStatement(stmt, spec, startLine, endLine, existingIdentifiers);
            if (rewrittenStmt is not null)
            {
                return PrependCounters(prefixCounters, rewrittenStmt);
            }
        }

        return PrependCounters(prefixCounters, [stmt]);
    }

    private StatementSyntax RewriteLoopStatement(
        StatementSyntax loopStmt,
        MethodInstrumentationSpec spec,
        int startLine,
        int endLine,
        HashSet<string> existingIdentifiers)
    {
        var wantsLoop = spec.WantsKind(ProbeKindNames.Loop) && spec.MatchesLine(ProbeKindNames.Loop, startLine, endLine);
        var originalBody = GetLoopBody(loopStmt);
        var rewrittenBody = RewriteEmbeddedStatement(originalBody, spec, existingIdentifiers);

        if (!wantsLoop)
        {
            return WithLoopBody(loopStmt, rewrittenBody);
        }

        if (ContainsDirectGotoOrLabel(loopStmt))
        {
            AddSkipped(spec, startLine, "LoopGotoControlFlow", "Loop contains goto or labeled statement and is skipped.");
            return WithLoopBody(loopStmt, rewrittenBody);
        }

        var loopKind = loopStmt switch
        {
            ForStatementSyntax => "for",
            ForEachStatementSyntax => "foreach",
            WhileStatementSyntax => "while",
            DoStatementSyntax => "do-while",
            _ => "loop"
        };

        var meta = RegisterProbe(spec, ProbeKindNames.Loop, startLine, endLine,
            $"{spec.ShortTypeName}.{spec.Symbol.Name} [loop {loopKind} @L{startLine}]", loopKind);
        InsertedProbeCount++;

        var loopVar = PickUniqueIdentifier(existingIdentifiers, "__probe_loop");
        var oceVar = PickUniqueIdentifier(existingIdentifiers, "__probe_oce");
        var exVar = PickUniqueIdentifier(existingIdentifiers, "__probe_ex");

        var bodyStatements = rewrittenBody is BlockSyntax b
            ? b.Statements
            : SyntaxFactory.SingletonList(rewrittenBody);

        var iterationTry = SyntaxFactory.TryStatement(
            SyntaxFactory.Block(bodyStatements),
            default,
            SyntaxFactory.FinallyClause(
                SyntaxFactory.Block(SyntaxFactory.ParseStatement($"    {loopVar}.EndIteration();\r\n"))));

        var instrumentedLoopBody = SyntaxFactory.Block(
            SyntaxFactory.ParseStatement($"    {loopVar}.BeginIteration();\r\n"),
            iterationTry);

        var updatedLoop = WithLoopBody(loopStmt, instrumentedLoopBody).WithoutLeadingTrivia();

        var escapedId = SymbolDisplay.FormatLiteral(meta.ProbeId, quote: true);
        var enterStmt = SyntaxFactory.ParseStatement($"    var {loopVar} = global::Probe.Runtime.ProbeLoopScope.Enter({escapedId});\r\n");

        var outerTry = BuildTryCatchFinally(
            SyntaxFactory.SingletonList(updatedLoop),
            loopVar,
            oceVar,
            exVar);

        return SyntaxFactory.Block(enterStmt, outerTry)
            .WithLeadingTrivia(loopStmt.GetLeadingTrivia())
            .WithTrailingTrivia(loopStmt.GetTrailingTrivia());
    }

    private StatementSyntax RewriteIfStatement(
        IfStatementSyntax ifStmt,
        MethodInstrumentationSpec spec,
        HashSet<string> existingIdentifiers)
    {
        var ifLine = ifStmt.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
        var ifEndLine = ifStmt.GetLocation().GetLineSpan().EndLinePosition.Line + 1;
        var wantsBranch = spec.WantsKind(ProbeKindNames.Branch) && spec.MatchesLine(ProbeKindNames.Branch, ifLine, ifEndLine);

        if (spec.WantsKind(ProbeKindNames.Await) &&
            spec.MatchesLine(ProbeKindNames.Await, ifLine, ifLine) &&
            FindDirectNodes<AwaitExpressionSyntax>(ifStmt.Condition).Any())
        {
            AddSkipped(spec, ifLine, "ComplexAwaitContext",
                "Await expression inside if-condition is skipped to preserve control-flow semantics.");
        }

        var rewrittenThen = RewriteEmbeddedStatement(ifStmt.Statement, spec, existingIdentifiers);
        if (wantsBranch)
        {
            var thenLine = ifStmt.Statement.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            var meta = RegisterProbe(spec, ProbeKindNames.Branch, thenLine, thenLine,
                $"{spec.ShortTypeName}.{spec.Symbol.Name} [branch if-true @L{ifLine}]",
                $"if ({TruncateDetail(ifStmt.Condition.ToString())})");
            InsertedProbeCount++;
            rewrittenThen = PrependBranchHit(rewrittenThen, meta.ProbeId);
        }

        ElseClauseSyntax? rewrittenElse = ifStmt.Else;
        if (rewrittenElse is not null)
        {
            if (rewrittenElse.Statement is IfStatementSyntax elseIf)
            {
                rewrittenElse = rewrittenElse.WithStatement(RewriteIfStatement(elseIf, spec, existingIdentifiers));
            }
            else
            {
                var elseBody = RewriteEmbeddedStatement(rewrittenElse.Statement, spec, existingIdentifiers);
                var elseLine = rewrittenElse.ElseKeyword.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                if (spec.WantsKind(ProbeKindNames.Branch) && spec.MatchesLine(ProbeKindNames.Branch, elseLine, elseLine))
                {
                    var meta = RegisterProbe(spec, ProbeKindNames.Branch, elseLine, elseLine,
                        $"{spec.ShortTypeName}.{spec.Symbol.Name} [branch else @L{elseLine}]", "else");
                    InsertedProbeCount++;
                    elseBody = PrependBranchHit(elseBody, meta.ProbeId);
                }
                rewrittenElse = rewrittenElse.WithStatement(elseBody);
            }
        }

        return ifStmt.WithStatement(rewrittenThen).WithElse(rewrittenElse);
    }

    private StatementSyntax RewriteSwitchStatement(
        SwitchStatementSyntax switchStmt,
        MethodInstrumentationSpec spec,
        HashSet<string> existingIdentifiers)
    {
        var newSections = new List<SwitchSectionSyntax>(switchStmt.Sections.Count);
        foreach (var section in switchStmt.Sections)
        {
            var secLine = section.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            var secEndLine = section.GetLocation().GetLineSpan().EndLinePosition.Line + 1;

            var rewrittenStmts = new List<StatementSyntax>();
            foreach (var s in section.Statements)
            {
                rewrittenStmts.AddRange(RewriteStatement(s, spec, existingIdentifiers));
            }

            if (rewrittenStmts.Count > 0 &&
                spec.WantsKind(ProbeKindNames.Branch) &&
                spec.MatchesLine(ProbeKindNames.Branch, secLine, secEndLine))
            {
                var labelText = TruncateDetail(string.Join(" ", section.Labels.Select(l => l.ToString().Trim())));
                var meta = RegisterProbe(spec, ProbeKindNames.Branch, secLine, secLine,
                    $"{spec.ShortTypeName}.{spec.Symbol.Name} [branch switch {labelText} @L{secLine}]", labelText);
                InsertedProbeCount++;
                rewrittenStmts.Insert(0, CreateBranchHitStatement(meta.ProbeId));
            }

            newSections.Add(section.WithStatements(SyntaxFactory.List(rewrittenStmts)));
        }

        return switchStmt.WithSections(SyntaxFactory.List(newSections));
    }

    private StatementSyntax RewriteTryStatement(
        TryStatementSyntax tryStmt,
        MethodInstrumentationSpec spec,
        HashSet<string> existingIdentifiers)
    {
        var newTryBlock = RewriteBlockStatements(tryStmt.Block, spec, existingIdentifiers);
        var newCatches = new List<CatchClauseSyntax>(tryStmt.Catches.Count);
        foreach (var c in tryStmt.Catches)
        {
            newCatches.Add(c.WithBlock(RewriteBlockStatements(c.Block, spec, existingIdentifiers)));
        }

        var newFinally = tryStmt.Finally is not null
            ? tryStmt.Finally.WithBlock(RewriteBlockStatements(tryStmt.Finally.Block, spec, existingIdentifiers))
            : null;

        return tryStmt
            .WithBlock(newTryBlock)
            .WithCatches(SyntaxFactory.List(newCatches))
            .WithFinally(newFinally);
    }

    private StatementSyntax RewriteEmbeddedStatement(
        StatementSyntax embedded,
        MethodInstrumentationSpec spec,
        HashSet<string> existingIdentifiers)
    {
        if (embedded is BlockSyntax b)
        {
            return RewriteBlockStatements(b, spec, existingIdentifiers);
        }

        var rewritten = RewriteStatement(embedded, spec, existingIdentifiers);
        return rewritten.Count == 1 ? rewritten[0] : SyntaxFactory.Block(rewritten);
    }

    private IReadOnlyList<StatementSyntax>? TryRewriteAwaitStatement(
        StatementSyntax stmt,
        List<AwaitExpressionSyntax> directAwaits,
        MethodInstrumentationSpec spec,
        int startLine,
        int endLine,
        HashSet<string> existingIdentifiers)
    {
        if (directAwaits.Count != 1 || ContainsOutOrPatternDeclaration(stmt))
        {
            AddSkipped(spec, startLine, "ComplexAwaitContext",
                "Statement contains multiple awaits or pattern/out declarations; skipped to preserve evaluation order and scope.");
            return null;
        }

        var awaitExpr = directAwaits[0];
        var detail = DescribeAwaitTarget(awaitExpr);

        // 1. ExpressionStatement: `await expr;` or `target = await expr;`
        if (stmt is ExpressionStatementSyntax exprStmt)
        {
            var isDirectAwait = exprStmt.Expression == awaitExpr;
            var isSimpleAssignAwait = exprStmt.Expression is AssignmentExpressionSyntax assign &&
                                      assign.OperatorToken.IsKind(SyntaxKind.EqualsToken) &&
                                      assign.Right == awaitExpr &&
                                      assign.Left is IdentifierNameSyntax or MemberAccessExpressionSyntax;

            if (isDirectAwait || isSimpleAssignAwait)
            {
                var meta = RegisterProbe(spec, ProbeKindNames.Await, startLine, endLine,
                    $"{spec.ShortTypeName}.{spec.Symbol.Name} [await {detail} @L{startLine}]", detail);
                InsertedProbeCount++;
                return [WrapSingleStatementInProbeScope(stmt, meta.ProbeId, ProbeKindNames.Await, existingIdentifiers)];
            }
        }

        // 2. ReturnStatement: `return await expr;`
        if (stmt is ReturnStatementSyntax retStmt && retStmt.Expression == awaitExpr)
        {
            var meta = RegisterProbe(spec, ProbeKindNames.Await, startLine, endLine,
                $"{spec.ShortTypeName}.{spec.Symbol.Name} [await {detail} @L{startLine}]", detail);
            InsertedProbeCount++;
            return [WrapSingleStatementInProbeScope(stmt, meta.ProbeId, ProbeKindNames.Await, existingIdentifiers)];
        }

        // 3. LocalDeclarationStatement: `var x = await expr;` (non-using, non-await-using, single declarator)
        if (stmt is LocalDeclarationStatementSyntax localDecl &&
            localDecl.UsingKeyword.IsKind(SyntaxKind.None) &&
            localDecl.AwaitKeyword.IsKind(SyntaxKind.None) &&
            !localDecl.IsConst &&
            localDecl.Declaration.Variables.Count == 1 &&
            localDecl.Declaration.Variables[0].Initializer?.Value == awaitExpr)
        {
            var split = TrySplitLocalDeclarationForScoping(localDecl, spec, startLine, endLine,
                ProbeKindNames.Await, $"{spec.ShortTypeName}.{spec.Symbol.Name} [await {detail} @L{startLine}]", detail, existingIdentifiers);
            if (split is not null)
            {
                return split;
            }
            return null;
        }

        AddSkipped(spec, startLine, "ComplexAwaitContext",
            "Await expression is embedded in a complex statement or await-using declaration; skipped to preserve exact semantics.");
        return null;
    }

    private IReadOnlyList<StatementSyntax>? TryRewriteInvocationStatement(
        StatementSyntax stmt,
        List<InvocationExpressionSyntax> directInvocations,
        MethodInstrumentationSpec spec,
        int startLine,
        int endLine,
        HashSet<string> existingIdentifiers)
    {
        if (ContainsOutOrPatternDeclaration(stmt))
        {
            AddSkipped(spec, startLine, "DeclaresOutOrPatternVariable",
                "Invocation statement declares an out/pattern variable that may be used in outer scope; skipped.");
            return null;
        }

        // 1. ExpressionStatement: `foo();` or `x = foo();`
        if (stmt is ExpressionStatementSyntax exprStmt)
        {
            InvocationExpressionSyntax? targetInv = exprStmt.Expression as InvocationExpressionSyntax;
            if (targetInv is null &&
                exprStmt.Expression is AssignmentExpressionSyntax assign &&
                assign.OperatorToken.IsKind(SyntaxKind.EqualsToken) &&
                assign.Left is IdentifierNameSyntax or MemberAccessExpressionSyntax)
            {
                targetInv = assign.Right as InvocationExpressionSyntax;
            }

            if (targetInv is not null && !IsProbeRuntimeOrNameof(targetInv))
            {
                var detail = DescribeInvocation(targetInv);
                var meta = RegisterProbe(spec, ProbeKindNames.Invocation, startLine, endLine,
                    $"{spec.ShortTypeName}.{spec.Symbol.Name} [call {detail} @L{startLine}]", detail);
                InsertedProbeCount++;
                return [WrapSingleStatementInProbeScope(stmt, meta.ProbeId, ProbeKindNames.Invocation, existingIdentifiers)];
            }
        }

        // 2. ReturnStatement: `return foo();`
        if (stmt is ReturnStatementSyntax retStmt && retStmt.Expression is InvocationExpressionSyntax retInv && !IsProbeRuntimeOrNameof(retInv))
        {
            var detail = DescribeInvocation(retInv);
            var meta = RegisterProbe(spec, ProbeKindNames.Invocation, startLine, endLine,
                $"{spec.ShortTypeName}.{spec.Symbol.Name} [call {detail} @L{startLine}]", detail);
            InsertedProbeCount++;
            return [WrapSingleStatementInProbeScope(stmt, meta.ProbeId, ProbeKindNames.Invocation, existingIdentifiers)];
        }

        // 3. LocalDeclarationStatement: `var x = foo();`
        if (stmt is LocalDeclarationStatementSyntax localDecl &&
            localDecl.UsingKeyword.IsKind(SyntaxKind.None) &&
            localDecl.AwaitKeyword.IsKind(SyntaxKind.None) &&
            !localDecl.IsConst &&
            localDecl.Declaration.Variables.Count == 1 &&
            localDecl.Declaration.Variables[0].Initializer?.Value is InvocationExpressionSyntax initInv &&
            !IsProbeRuntimeOrNameof(initInv))
        {
            var detail = DescribeInvocation(initInv);
            return TrySplitLocalDeclarationForScoping(localDecl, spec, startLine, endLine,
                ProbeKindNames.Invocation, $"{spec.ShortTypeName}.{spec.Symbol.Name} [call {detail} @L{startLine}]", detail, existingIdentifiers);
        }

        return null;
    }

    private IReadOnlyList<StatementSyntax>? TryRewriteGenericStatement(
        StatementSyntax stmt,
        MethodInstrumentationSpec spec,
        int startLine,
        int endLine,
        HashSet<string> existingIdentifiers)
    {
        if (stmt is BreakStatementSyntax or ContinueStatementSyntax or GotoStatementSyntax or LabeledStatementSyntax
            or EmptyStatementSyntax or YieldStatementSyntax or LocalFunctionStatementSyntax)
        {
            return null;
        }

        if (ContainsOutOrPatternDeclaration(stmt))
        {
            return null;
        }

        var detail = TruncateDetail(stmt.ToString());

        if (stmt is ExpressionStatementSyntax or ReturnStatementSyntax or ThrowStatementSyntax)
        {
            var meta = RegisterProbe(spec, ProbeKindNames.Statement, startLine, endLine,
                $"{spec.ShortTypeName}.{spec.Symbol.Name} [stmt @L{startLine}]", detail);
            InsertedProbeCount++;
            return [WrapSingleStatementInProbeScope(stmt, meta.ProbeId, ProbeKindNames.Statement, existingIdentifiers)];
        }

        if (stmt is LocalDeclarationStatementSyntax localDecl &&
            localDecl.UsingKeyword.IsKind(SyntaxKind.None) &&
            localDecl.AwaitKeyword.IsKind(SyntaxKind.None) &&
            !localDecl.IsConst &&
            localDecl.Declaration.Variables.Count == 1 &&
            localDecl.Declaration.Variables[0].Initializer is not null)
        {
            return TrySplitLocalDeclarationForScoping(localDecl, spec, startLine, endLine,
                ProbeKindNames.Statement, $"{spec.ShortTypeName}.{spec.Symbol.Name} [stmt @L{startLine}]", detail, existingIdentifiers);
        }

        return null;
    }

    private IReadOnlyList<StatementSyntax>? TrySplitLocalDeclarationForScoping(
        LocalDeclarationStatementSyntax localDecl,
        MethodInstrumentationSpec spec,
        int startLine,
        int endLine,
        string probeKind,
        string symbolDisplay,
        string detail,
        HashSet<string> existingIdentifiers)
    {
        var declarator = localDecl.Declaration.Variables[0];
        var initExpr = declarator.Initializer?.Value;
        if (initExpr is null)
        {
            return null;
        }

        var localSymbol = _semanticModel.GetDeclaredSymbol(declarator) as ILocalSymbol;
        if (localSymbol is null)
        {
            AddSkipped(spec, startLine, "UnresolvedLocalSymbol", "Could not resolve local variable symbol for split declaration.");
            return null;
        }

        if (localSymbol.IsRef || localSymbol.Type.IsRefLikeType || localSymbol.Type.IsAnonymousType ||
            localSymbol.Type.TypeKind is TypeKind.Error or TypeKind.FunctionPointer or TypeKind.Pointer ||
            ContainsAnonymousType(localSymbol.Type))
        {
            AddSkipped(spec, startLine, "UnsupportedLocalVariableType",
                $"Local variable '{localSymbol.Name}' uses a ref/ref-struct/anonymous/pointer type that cannot be split safely.");
            return null;
        }

        var explicitTypeText = localSymbol.Type.ToDisplayString(FullyQualifiedTypeWithNullable);
        // Preserve the original identifier token verbatim (including `@` escaping on C# keywords like `@event`)
        // and construct both declaration and assignment via Roslyn syntax nodes rather than string interpolation.
        var identifierToken = declarator.Identifier.WithoutTrivia();

        var declOnly = SyntaxFactory.LocalDeclarationStatement(
            SyntaxFactory.VariableDeclaration(
                SyntaxFactory.ParseTypeName(explicitTypeText).WithTrailingTrivia(SyntaxFactory.Space),
                SyntaxFactory.SingletonSeparatedList(SyntaxFactory.VariableDeclarator(identifierToken))))
            .WithLeadingTrivia(localDecl.GetLeadingTrivia())
            .WithTrailingTrivia(SyntaxFactory.CarriageReturnLineFeed);

        var assignStmt = SyntaxFactory.ExpressionStatement(
            SyntaxFactory.AssignmentExpression(
                SyntaxKind.SimpleAssignmentExpression,
                SyntaxFactory.IdentifierName(identifierToken),
                initExpr.WithoutTrivia()))
            .WithTrailingTrivia(SyntaxFactory.CarriageReturnLineFeed);

        var meta = RegisterProbe(spec, probeKind, startLine, endLine, symbolDisplay, detail);
        InsertedProbeCount++;

        var wrappedAssign = WrapStatementsInProbeScope(
            [assignStmt],
            meta.ProbeId,
            probeKind,
            existingIdentifiers)
            .WithTrailingTrivia(localDecl.GetTrailingTrivia());

        return [declOnly, wrappedAssign];
    }

    private bool ValidateBlockSliceSafety(
        SyntaxList<StatementSyntax> statements,
        int firstIdx,
        int lastIdx,
        MethodInstrumentationSpec spec,
        LineRange range)
    {
        for (var i = firstIdx; i <= lastIdx; i++)
        {
            var s = statements[i];
            if (ContainsDirectGotoOrLabel(s))
            {
                AddSkipped(spec, range.Start, "BlockGotoControlFlow",
                    $"Selected block L{range.Start}-L{range.End} contains goto/label control flow; skipped.");
                return false;
            }

            if (s is LocalDeclarationStatementSyntax ld &&
                !ld.UsingKeyword.IsKind(SyntaxKind.None) &&
                lastIdx < statements.Count - 1)
            {
                AddSkipped(spec, range.Start, "BlockUsingLifetime",
                    $"Selected block L{range.Start}-L{range.End} contains a using-declaration whose disposal would be shortened; skipped.");
                return false;
            }
        }

        var sliceFlow = _semanticModel.AnalyzeDataFlow(statements[firstIdx], statements[lastIdx]);
        if (sliceFlow is null || !sliceFlow.Succeeded)
        {
            AddSkipped(spec, range.Start, "BlockDataFlowFailed",
                $"Roslyn data-flow analysis failed for block L{range.Start}-L{range.End}; skipped.");
            return false;
        }

        if (sliceFlow.VariablesDeclared.Length > 0 && lastIdx < statements.Count - 1)
        {
            var afterFlow = _semanticModel.AnalyzeDataFlow(statements[lastIdx + 1], statements[^1]);
            if (afterFlow is null || !afterFlow.Succeeded)
            {
                AddSkipped(spec, range.Start, "BlockDataFlowFailed",
                    $"Roslyn data-flow analysis failed for statements after block L{range.Start}-L{range.End}; skipped.");
                return false;
            }

            var usedAfter = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            foreach (var v in afterFlow.ReadInside) usedAfter.Add(v);
            foreach (var v in afterFlow.WrittenInside) usedAfter.Add(v);
            foreach (var v in afterFlow.CapturedInside) usedAfter.Add(v);

            foreach (var declared in sliceFlow.VariablesDeclared)
            {
                if (usedAfter.Contains(declared))
                {
                    AddSkipped(spec, range.Start, "BlockVariableEscapesScope",
                        $"Variable '{declared.Name}' declared inside block L{range.Start}-L{range.End} is referenced after the block; skipped to preserve scope.");
                    return false;
                }
            }
        }

        return true;
    }

    private BlockSyntax WrapMethodBody(
        BlockSyntax workingBody,
        string probeId,
        string filePath,
        int originalBodyStartLine,
        int originalCloseBraceLine,
        bool convertedFromExpressionBody,
        SyntaxTriviaList methodTrailingTrivia,
        HashSet<string> existingIdentifiers)
    {
        var scopeVar = PickUniqueIdentifier(existingIdentifiers, "__probe_scope");
        var oceVar = PickUniqueIdentifier(existingIdentifiers, "__probe_oce");
        var exVar = PickUniqueIdentifier(existingIdentifiers, "__probe_ex");

        var escapedProbeId = SymbolDisplay.FormatLiteral(probeId, quote: true);
        var hasFilePath = !string.IsNullOrWhiteSpace(filePath);
        var escapedFilePath = hasFilePath ? SymbolDisplay.FormatLiteral(filePath, quote: true) : null;

        var enterStatement = SyntaxFactory.ParseStatement(
            $"    var {scopeVar} = global::Probe.Runtime.ProbeScope.Enter({escapedProbeId});\r\n");

        if (hasFilePath)
        {
            enterStatement = enterStatement.WithLeadingTrivia(
                SyntaxFactory.ParseLeadingTrivia("#line hidden\r\n    "));
        }

        var innerStatements = workingBody.Statements;
        if (hasFilePath && innerStatements.Count > 0)
        {
            var first = innerStatements[0];
            var lineDirective = SyntaxFactory.ParseLeadingTrivia($"#line {originalBodyStartLine} {escapedFilePath}\r\n");
            first = first.WithLeadingTrivia(lineDirective.AddRange(first.GetLeadingTrivia()));
            innerStatements = innerStatements.Replace(innerStatements[0], first);
        }

        var originalCloseLeadingTrivia = !convertedFromExpressionBody
            ? workingBody.CloseBraceToken.LeadingTrivia
            : SyntaxFactory.TriviaList();

        var tryCloseLeading = hasFilePath
            ? originalCloseLeadingTrivia.AddRange(SyntaxFactory.ParseLeadingTrivia("\r\n#line hidden\r\n    "))
            : originalCloseLeadingTrivia.Add(SyntaxFactory.Whitespace("    "));

        var tryBlock = SyntaxFactory.Block(
            SyntaxFactory.Token(SyntaxKind.OpenBraceToken)
                .WithLeadingTrivia(SyntaxFactory.Whitespace("    "))
                .WithTrailingTrivia(SyntaxFactory.CarriageReturnLineFeed),
            innerStatements,
            SyntaxFactory.Token(SyntaxKind.CloseBraceToken)
                .WithLeadingTrivia(tryCloseLeading)
                .WithTrailingTrivia(SyntaxFactory.CarriageReturnLineFeed));

        var tryStatement = BuildTryCatchFinallyFromBlock(tryBlock, scopeVar, oceVar, exVar);

        var closeBraceLeading = hasFilePath
            ? SyntaxFactory.ParseLeadingTrivia($"#line {originalCloseBraceLine} {escapedFilePath}\r\n")
            : SyntaxFactory.TriviaList();

        return SyntaxFactory.Block(
            SyntaxFactory.Token(SyntaxKind.OpenBraceToken)
                .WithLeadingTrivia(SyntaxFactory.CarriageReturnLineFeed)
                .WithTrailingTrivia(SyntaxFactory.CarriageReturnLineFeed),
            SyntaxFactory.List<StatementSyntax>([enterStatement, tryStatement]),
            SyntaxFactory.Token(SyntaxKind.CloseBraceToken)
                .WithLeadingTrivia(closeBraceLeading)
                .WithTrailingTrivia(methodTrailingTrivia));
    }

    private BlockSyntax WrapSingleStatementInProbeScope(
        StatementSyntax stmt,
        string probeId,
        string eventType,
        HashSet<string> existingIdentifiers)
    {
        return WrapStatementsInProbeScope(
            [stmt.WithoutLeadingTrivia().WithoutTrailingTrivia().WithTrailingTrivia(SyntaxFactory.CarriageReturnLineFeed)],
            probeId,
            eventType,
            existingIdentifiers)
            .WithLeadingTrivia(stmt.GetLeadingTrivia())
            .WithTrailingTrivia(stmt.GetTrailingTrivia());
    }

    private BlockSyntax WrapStatementsInProbeScope(
        IEnumerable<StatementSyntax> statements,
        string probeId,
        string eventType,
        HashSet<string> existingIdentifiers)
    {
        var scopeVar = PickUniqueIdentifier(existingIdentifiers, "__probe_inner");
        var oceVar = PickUniqueIdentifier(existingIdentifiers, "__probe_oce");
        var exVar = PickUniqueIdentifier(existingIdentifiers, "__probe_ex");

        var escapedId = SymbolDisplay.FormatLiteral(probeId, quote: true);
        var escapedType = SymbolDisplay.FormatLiteral(eventType, quote: true);
        var enterStmt = SyntaxFactory.ParseStatement(
            $"    var {scopeVar} = global::Probe.Runtime.ProbeScope.Enter({escapedId}, {escapedType});\r\n");

        var tryStmt = BuildTryCatchFinally(SyntaxFactory.List(statements), scopeVar, oceVar, exVar);
        return SyntaxFactory.Block(enterStmt, tryStmt)
            .WithTrailingTrivia(SyntaxFactory.CarriageReturnLineFeed);
    }

    private static TryStatementSyntax BuildTryCatchFinally(
        SyntaxList<StatementSyntax> innerStatements,
        string scopeVar,
        string oceVar,
        string exVar)
    {
        var tryBlock = SyntaxFactory.Block(
            SyntaxFactory.Token(SyntaxKind.OpenBraceToken).WithLeadingTrivia(SyntaxFactory.Whitespace("    ")).WithTrailingTrivia(SyntaxFactory.CarriageReturnLineFeed),
            innerStatements,
            SyntaxFactory.Token(SyntaxKind.CloseBraceToken).WithLeadingTrivia(SyntaxFactory.Whitespace("    ")).WithTrailingTrivia(SyntaxFactory.CarriageReturnLineFeed));

        return BuildTryCatchFinallyFromBlock(tryBlock, scopeVar, oceVar, exVar);
    }

    private static TryStatementSyntax BuildTryCatchFinallyFromBlock(
        BlockSyntax tryBlock,
        string scopeVar,
        string oceVar,
        string exVar)
    {
        var catchCanceled = SyntaxFactory.CatchClause(
            SyntaxFactory.CatchDeclaration(
                SyntaxFactory.ParseTypeName("global::System.OperationCanceledException").WithTrailingTrivia(SyntaxFactory.Space),
                SyntaxFactory.Identifier(oceVar)),
            filter: null,
            SyntaxFactory.Block(
                SyntaxFactory.ParseStatement($"        {scopeVar}.RecordCanceled({oceVar});\r\n"),
                SyntaxFactory.ParseStatement("        throw;\r\n"))
                .WithOpenBraceToken(SyntaxFactory.Token(SyntaxKind.OpenBraceToken).WithLeadingTrivia(SyntaxFactory.Whitespace("    ")).WithTrailingTrivia(SyntaxFactory.CarriageReturnLineFeed))
                .WithCloseBraceToken(SyntaxFactory.Token(SyntaxKind.CloseBraceToken).WithLeadingTrivia(SyntaxFactory.Whitespace("    ")).WithTrailingTrivia(SyntaxFactory.CarriageReturnLineFeed)))
            .WithCatchKeyword(SyntaxFactory.Token(SyntaxKind.CatchKeyword).WithLeadingTrivia(SyntaxFactory.Whitespace("    ")).WithTrailingTrivia(SyntaxFactory.Space));

        var catchException = SyntaxFactory.CatchClause(
            SyntaxFactory.CatchDeclaration(
                SyntaxFactory.ParseTypeName("global::System.Exception").WithTrailingTrivia(SyntaxFactory.Space),
                SyntaxFactory.Identifier(exVar)),
            filter: null,
            SyntaxFactory.Block(
                SyntaxFactory.ParseStatement($"        {scopeVar}.RecordException({exVar});\r\n"),
                SyntaxFactory.ParseStatement("        throw;\r\n"))
                .WithOpenBraceToken(SyntaxFactory.Token(SyntaxKind.OpenBraceToken).WithLeadingTrivia(SyntaxFactory.Whitespace("    ")).WithTrailingTrivia(SyntaxFactory.CarriageReturnLineFeed))
                .WithCloseBraceToken(SyntaxFactory.Token(SyntaxKind.CloseBraceToken).WithLeadingTrivia(SyntaxFactory.Whitespace("    ")).WithTrailingTrivia(SyntaxFactory.CarriageReturnLineFeed)))
            .WithCatchKeyword(SyntaxFactory.Token(SyntaxKind.CatchKeyword).WithLeadingTrivia(SyntaxFactory.Whitespace("    ")).WithTrailingTrivia(SyntaxFactory.Space));

        var finallyClause = SyntaxFactory.FinallyClause(
            SyntaxFactory.Block(
                SyntaxFactory.ParseStatement($"        {scopeVar}.Dispose();\r\n"))
                .WithOpenBraceToken(SyntaxFactory.Token(SyntaxKind.OpenBraceToken).WithLeadingTrivia(SyntaxFactory.Whitespace("    ")).WithTrailingTrivia(SyntaxFactory.CarriageReturnLineFeed))
                .WithCloseBraceToken(SyntaxFactory.Token(SyntaxKind.CloseBraceToken).WithLeadingTrivia(SyntaxFactory.Whitespace("    ")).WithTrailingTrivia(SyntaxFactory.CarriageReturnLineFeed)))
            .WithFinallyKeyword(SyntaxFactory.Token(SyntaxKind.FinallyKeyword).WithLeadingTrivia(SyntaxFactory.Whitespace("    ")).WithTrailingTrivia(SyntaxFactory.CarriageReturnLineFeed));

        return SyntaxFactory.TryStatement(
            tryBlock,
            SyntaxFactory.List([catchCanceled, catchException]),
            finallyClause)
            .WithTryKeyword(SyntaxFactory.Token(SyntaxKind.TryKeyword)
                .WithLeadingTrivia(SyntaxFactory.Whitespace("    "))
                .WithTrailingTrivia(SyntaxFactory.CarriageReturnLineFeed));
    }

    private List<StatementSyntax> BuildSafeParameterValueProbes(MethodInstrumentationSpec spec, int line)
    {
        var statements = new List<StatementSyntax>();
        foreach (var param in spec.Symbol.Parameters)
        {
            if (param.RefKind is RefKind.Out or RefKind.Ref || param.Type.IsRefLikeType)
            {
                continue;
            }

            var rawName = param.Name;
            var safeIdent = SyntaxFacts.GetKeywordKind(rawName) != SyntaxKind.None ||
                            SyntaxFacts.GetContextualKeywordKind(rawName) != SyntaxKind.None
                ? "@" + rawName
                : rawName;
            string? valueKind = null;
            string? exprText = null;

            switch (param.Type.SpecialType)
            {
                case SpecialType.System_Int32 or SpecialType.System_Int64 or SpecialType.System_Int16 or SpecialType.System_Byte:
                    valueKind = "numeric";
                    exprText = $"(long){safeIdent}";
                    break;
                case SpecialType.System_Boolean:
                    valueKind = "boolean";
                    exprText = $"{safeIdent} ? 1L : 0L";
                    break;
                case SpecialType.System_String:
                    valueKind = "string_length";
                    exprText = $"{safeIdent} is null ? -1L : (long){safeIdent}.Length";
                    break;
                default:
                    if (param.Type is IArrayTypeSymbol)
                    {
                        valueKind = "array_length";
                        exprText = $"{safeIdent} is null ? -1L : (long){safeIdent}.Length";
                    }
                    else if (ImplementsCountCollection(param.Type))
                    {
                        valueKind = "collection_count";
                        exprText = $"{safeIdent} is null ? -1L : (long){safeIdent}.Count";
                    }
                    else if (param.Type.IsReferenceType)
                    {
                        valueKind = "null_check";
                        exprText = $"{safeIdent} is not null ? 1L : 0L";
                    }
                    break;
            }

            if (valueKind is not null && exprText is not null)
            {
                var meta = RegisterProbe(spec, ProbeKindNames.Value, line, line,
                    $"{spec.ShortTypeName}.{spec.Symbol.Name} [value {rawName}:{valueKind} @L{line}]",
                    $"{rawName}:{valueKind}");
                InsertedProbeCount++;
                var escapedId = SymbolDisplay.FormatLiteral(meta.ProbeId, quote: true);
                var escapedKind = SymbolDisplay.FormatLiteral(valueKind, quote: true);
                statements.Add(SyntaxFactory.ParseStatement(
                    $"    global::Probe.Runtime.ProbeScope.RecordValue({escapedId}, {escapedKind}, {exprText});\r\n"));
            }
        }

        return statements;
    }

    private static bool ImplementsCountCollection(ITypeSymbol type)
    {
        if (type is not INamedTypeSymbol named) return false;
        // Strictly check ICollection / IReadOnlyCollection<T> — NEVER enumerate IEnumerable!
        if (IsCountCollectionInterface(named)) return true;
        return named.AllInterfaces.Any(IsCountCollectionInterface);
    }

    private static bool IsCountCollectionInterface(INamedTypeSymbol iface)
    {
        var ns = iface.ContainingNamespace?.ToDisplayString();
        return (ns == "System.Collections" && iface.Name == "ICollection") ||
               (ns == "System.Collections.Generic" && iface.Name is "ICollection" or "IReadOnlyCollection");
    }

    private ProbeMetadata RegisterProbe(
        MethodInstrumentationSpec spec,
        string probeKind,
        int startLine,
        int endLine,
        string symbolDisplay,
        string? detail,
        string? explicitProbeId = null)
    {
        var probeId = _allocateProbeId(explicitProbeId);
        var meta = new ProbeMetadata
        {
            ProbeId = probeId,
            ProbeKind = probeKind,
            Project = spec.ProjectName,
            Assembly = spec.AssemblyName,
            Namespace = spec.Namespace,
            Type = spec.FullTypeName,
            Method = spec.Symbol.Name,
            SymbolDisplay = symbolDisplay,
            Signature = probeKind == ProbeKindNames.Method ? spec.Signature : $"{spec.Signature}::{probeKind}@L{startLine}",
            FilePath = spec.FilePath,
            RelativeFilePath = spec.RelativeFilePath,
            StartLine = startLine,
            EndLine = endLine,
            IsAsync = spec.Symbol.IsAsync,
            ReturnType = spec.Symbol.ReturnType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
            Detail = detail,
            SourceSha256 = spec.FileSha256,
            AvailableProbeTypes = probeKind == ProbeKindNames.Method ? spec.AvailableProbeTypes : []
        };
        _manifest.Probes.Add(meta);
        return meta;
    }

    private void AddSkipped(MethodInstrumentationSpec spec, int line, string reasonCode, string reason)
    {
        _manifest.Skipped.Add(new SkippedTarget
        {
            Project = spec.ProjectName,
            SymbolDisplay = spec.Signature,
            FilePath = spec.RelativeFilePath,
            Line = line,
            ReasonCode = reasonCode,
            Reason = reason
        });
    }

    private string DescribeAwaitTarget(AwaitExpressionSyntax awaitExpr)
    {
        var inner = awaitExpr.Expression;
        // Unwrap .ConfigureAwait(...) to describe the actual awaited operation clearly
        if (inner is InvocationExpressionSyntax inv &&
            inv.Expression is MemberAccessExpressionSyntax ma &&
            ma.Name.Identifier.ValueText == "ConfigureAwait")
        {
            inner = ma.Expression;
        }

        if (inner is InvocationExpressionSyntax targetInv)
        {
            return DescribeInvocation(targetInv);
        }

        return TruncateDetail(inner.ToString());
    }

    private string DescribeInvocation(InvocationExpressionSyntax inv)
    {
        var sym = _semanticModel.GetSymbolInfo(inv).Symbol as IMethodSymbol;
        if (sym is not null)
        {
            return sym.ContainingType is not null
                ? $"{sym.ContainingType.Name}.{sym.Name}"
                : sym.Name;
        }

        return TruncateDetail(inv.Expression.ToString());
    }

    private static StatementSyntax CreateBranchHitStatement(string probeId)
    {
        var escaped = SymbolDisplay.FormatLiteral(probeId, quote: true);
        return SyntaxFactory.ParseStatement($"    global::Probe.Runtime.ProbeScope.RecordBranchHit({escaped});\r\n");
    }

    private static StatementSyntax CreateCounterStatement(string probeId)
    {
        var escaped = SymbolDisplay.FormatLiteral(probeId, quote: true);
        return SyntaxFactory.ParseStatement($"    global::Probe.Runtime.ProbeScope.RecordCounter({escaped});\r\n");
    }

    private static StatementSyntax PrependBranchHit(StatementSyntax body, string probeId)
    {
        var hit = CreateBranchHitStatement(probeId);
        if (body is BlockSyntax b)
        {
            return b.WithStatements(b.Statements.Insert(0, hit));
        }

        return SyntaxFactory.Block(hit, body);
    }

    private static IReadOnlyList<StatementSyntax> PrependCounters(
        List<StatementSyntax>? counters,
        IReadOnlyList<StatementSyntax> main)
    {
        if (counters is null || counters.Count == 0)
        {
            return main;
        }

        var combined = new List<StatementSyntax>(counters.Count + main.Count);
        combined.AddRange(counters);
        combined.AddRange(main);
        return combined;
    }

    private static StatementSyntax GetLoopBody(StatementSyntax loop) => loop switch
    {
        ForStatementSyntax f => f.Statement,
        ForEachStatementSyntax fe => fe.Statement,
        WhileStatementSyntax w => w.Statement,
        DoStatementSyntax d => d.Statement,
        _ => throw new InvalidOperationException($"Not a loop statement: {loop.Kind()}")
    };

    private static StatementSyntax WithLoopBody(StatementSyntax loop, StatementSyntax newBody) => loop switch
    {
        ForStatementSyntax f => f.WithStatement(newBody),
        ForEachStatementSyntax fe => fe.WithStatement(newBody),
        WhileStatementSyntax w => w.WithStatement(newBody),
        DoStatementSyntax d => d.WithStatement(newBody),
        _ => loop
    };

    private static IEnumerable<TNode> FindDirectNodes<TNode>(SyntaxNode root) where TNode : SyntaxNode =>
        root.DescendantNodesAndSelf(n =>
            n is not LocalFunctionStatementSyntax &&
            n is not AnonymousFunctionExpressionSyntax &&
            n is not QueryExpressionSyntax)
            .OfType<TNode>();

    private static bool ContainsDirectGotoOrLabel(SyntaxNode root) =>
        FindDirectNodes<GotoStatementSyntax>(root).Any() ||
        FindDirectNodes<LabeledStatementSyntax>(root).Any();

    private static bool ContainsOutOrPatternDeclaration(SyntaxNode root) =>
        FindDirectNodes<DeclarationExpressionSyntax>(root).Any() ||
        FindDirectNodes<DeclarationPatternSyntax>(root).Any();

    private static bool IsProbeRuntimeOrNameof(InvocationExpressionSyntax inv)
    {
        var text = inv.Expression.ToString();
        return text == "nameof" || text.Contains("ProbeScope", StringComparison.Ordinal) || text.Contains("ProbeLoopScope", StringComparison.Ordinal);
    }

    private static bool ContainsAnonymousType(ITypeSymbol type)
    {
        if (type.IsAnonymousType) return true;
        if (type is INamedTypeSymbol named && named.IsGenericType)
        {
            return named.TypeArguments.Any(ContainsAnonymousType);
        }
        if (type is IArrayTypeSymbol arr)
        {
            return ContainsAnonymousType(arr.ElementType);
        }
        return false;
    }

    private static string TruncateDetail(string raw, int maxLen = 60)
    {
        var singleLine = raw.Replace("\r", " ").Replace("\n", " ").Trim();
        while (singleLine.Contains("  ", StringComparison.Ordinal))
        {
            singleLine = singleLine.Replace("  ", " ", StringComparison.Ordinal);
        }
        return singleLine.Length <= maxLen ? singleLine : singleLine[..(maxLen - 3)] + "...";
    }

    private static HashSet<string> CollectIdentifiers(MethodDeclarationSyntax method)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var token in method.DescendantTokens())
        {
            if (token.IsKind(SyntaxKind.IdentifierToken))
            {
                set.Add(token.ValueText);
            }
        }
        return set;
    }

    private string PickUniqueIdentifier(HashSet<string> existing, string baseName)
    {
        string candidate;
        do
        {
            _varSequence++;
            candidate = $"{baseName}_{_varSequence}";
        } while (!existing.Add(candidate));
        return candidate;
    }
}
