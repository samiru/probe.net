using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Probe.Core.Manifest;

namespace Probe.Roslyn;

public sealed class MethodProbeRewriter : CSharpSyntaxRewriter
{
    private readonly SemanticModel _semanticModel;
    private readonly IReadOnlyDictionary<MethodDeclarationSyntax, ProbeMetadata> _targets;
    private readonly string _originalFilePath;

    public MethodProbeRewriter(
        SemanticModel semanticModel,
        IReadOnlyDictionary<MethodDeclarationSyntax, ProbeMetadata> targets,
        string originalFilePath)
    {
        _semanticModel = semanticModel;
        _targets = targets;
        _originalFilePath = originalFilePath;
    }

    public int RewrittenCount { get; private set; }

    public override SyntaxNode? VisitMethodDeclaration(MethodDeclarationSyntax node)
    {
        if (!_targets.TryGetValue(node, out var metadata))
        {
            return base.VisitMethodDeclaration(node);
        }

        var symbol = _semanticModel.GetDeclaredSymbol(node);
        if (symbol is null)
        {
            return base.VisitMethodDeclaration(node);
        }

        var existingIdentifiers = CollectIdentifiers(node);
        var scopeVarName = PickUniqueIdentifier(existingIdentifiers, "__probe_scope");
        var exVarName = PickUniqueIdentifier(existingIdentifiers, "__probe_ex");
        var cancelExVarName = PickUniqueIdentifier(existingIdentifiers, "__probe_oce");

        var escapedProbeId = SymbolDisplay.FormatLiteral(metadata.ProbeId, quote: true);
        var hasFilePath = !string.IsNullOrWhiteSpace(_originalFilePath);
        var escapedFilePath = hasFilePath ? SymbolDisplay.FormatLiteral(_originalFilePath, quote: true) : null;

        BlockSyntax originalBlock;
        int originalBodyStartLine;
        int originalCloseBraceLine;

        if (node.Body is not null)
        {
            originalBlock = node.Body;
            var firstStmt = originalBlock.Statements.FirstOrDefault();
            originalBodyStartLine = firstStmt is not null
                ? firstStmt.GetLocation().GetLineSpan().StartLinePosition.Line + 1
                : originalBlock.OpenBraceToken.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            originalCloseBraceLine = originalBlock.CloseBraceToken.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
        }
        else if (node.ExpressionBody is not null)
        {
            var expr = node.ExpressionBody.Expression;
            originalBodyStartLine = expr.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            originalCloseBraceLine = node.SemicolonToken.GetLocation().GetLineSpan().EndLinePosition.Line + 1;

            var isVoidLike = symbol.ReturnsVoid ||
                             (symbol.IsAsync && MethodEligibilityAnalyzer.IsNonGenericTaskOrValueTask(symbol.ReturnType));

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

            originalBlock = SyntaxFactory.Block(innerStatement);
        }
        else
        {
            return base.VisitMethodDeclaration(node);
        }

        var enterStatement = SyntaxFactory.ParseStatement(
            $"    var {scopeVarName} = global::Probe.Runtime.ProbeScope.Enter({escapedProbeId});\r\n");

        if (hasFilePath)
        {
            enterStatement = enterStatement.WithLeadingTrivia(
                SyntaxFactory.ParseLeadingTrivia("#line hidden\r\n    "));
        }

        var innerStatements = originalBlock.Statements;
        if (hasFilePath && innerStatements.Count > 0)
        {
            var first = innerStatements[0];
            var lineDirective = SyntaxFactory.ParseLeadingTrivia($"#line {originalBodyStartLine} {escapedFilePath}\r\n");
            first = first.WithLeadingTrivia(lineDirective.AddRange(first.GetLeadingTrivia()));
            innerStatements = innerStatements.Replace(innerStatements[0], first);
        }

        var originalCloseLeadingTrivia = node.Body is not null
            ? node.Body.CloseBraceToken.LeadingTrivia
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

        var catchCanceled = SyntaxFactory.CatchClause(
            SyntaxFactory.CatchDeclaration(
                SyntaxFactory.ParseTypeName("global::System.OperationCanceledException").WithTrailingTrivia(SyntaxFactory.Space),
                SyntaxFactory.Identifier(cancelExVarName)),
            filter: null,
            SyntaxFactory.Block(
                SyntaxFactory.ParseStatement($"        {scopeVarName}.RecordCanceled({cancelExVarName});\r\n"),
                SyntaxFactory.ParseStatement("        throw;\r\n"))
                .WithOpenBraceToken(SyntaxFactory.Token(SyntaxKind.OpenBraceToken).WithLeadingTrivia(SyntaxFactory.Whitespace("    ")).WithTrailingTrivia(SyntaxFactory.CarriageReturnLineFeed))
                .WithCloseBraceToken(SyntaxFactory.Token(SyntaxKind.CloseBraceToken).WithLeadingTrivia(SyntaxFactory.Whitespace("    ")).WithTrailingTrivia(SyntaxFactory.CarriageReturnLineFeed)))
            .WithCatchKeyword(SyntaxFactory.Token(SyntaxKind.CatchKeyword).WithLeadingTrivia(SyntaxFactory.Whitespace("    ")).WithTrailingTrivia(SyntaxFactory.Space));

        var catchException = SyntaxFactory.CatchClause(
            SyntaxFactory.CatchDeclaration(
                SyntaxFactory.ParseTypeName("global::System.Exception").WithTrailingTrivia(SyntaxFactory.Space),
                SyntaxFactory.Identifier(exVarName)),
            filter: null,
            SyntaxFactory.Block(
                SyntaxFactory.ParseStatement($"        {scopeVarName}.RecordException({exVarName});\r\n"),
                SyntaxFactory.ParseStatement("        throw;\r\n"))
                .WithOpenBraceToken(SyntaxFactory.Token(SyntaxKind.OpenBraceToken).WithLeadingTrivia(SyntaxFactory.Whitespace("    ")).WithTrailingTrivia(SyntaxFactory.CarriageReturnLineFeed))
                .WithCloseBraceToken(SyntaxFactory.Token(SyntaxKind.CloseBraceToken).WithLeadingTrivia(SyntaxFactory.Whitespace("    ")).WithTrailingTrivia(SyntaxFactory.CarriageReturnLineFeed)))
            .WithCatchKeyword(SyntaxFactory.Token(SyntaxKind.CatchKeyword).WithLeadingTrivia(SyntaxFactory.Whitespace("    ")).WithTrailingTrivia(SyntaxFactory.Space));

        var finallyClause = SyntaxFactory.FinallyClause(
            SyntaxFactory.Block(
                SyntaxFactory.ParseStatement($"        {scopeVarName}.Dispose();\r\n"))
                .WithOpenBraceToken(SyntaxFactory.Token(SyntaxKind.OpenBraceToken).WithLeadingTrivia(SyntaxFactory.Whitespace("    ")).WithTrailingTrivia(SyntaxFactory.CarriageReturnLineFeed))
                .WithCloseBraceToken(SyntaxFactory.Token(SyntaxKind.CloseBraceToken).WithLeadingTrivia(SyntaxFactory.Whitespace("    ")).WithTrailingTrivia(SyntaxFactory.CarriageReturnLineFeed)))
            .WithFinallyKeyword(SyntaxFactory.Token(SyntaxKind.FinallyKeyword).WithLeadingTrivia(SyntaxFactory.Whitespace("    ")).WithTrailingTrivia(SyntaxFactory.CarriageReturnLineFeed));

        var tryStatement = SyntaxFactory.TryStatement(
            tryBlock,
            SyntaxFactory.List([catchCanceled, catchException]),
            finallyClause)
            .WithTryKeyword(SyntaxFactory.Token(SyntaxKind.TryKeyword)
                .WithLeadingTrivia(SyntaxFactory.Whitespace("    "))
                .WithTrailingTrivia(SyntaxFactory.CarriageReturnLineFeed));

        var closeBraceLeading = hasFilePath
            ? SyntaxFactory.ParseLeadingTrivia($"#line {originalCloseBraceLine} {escapedFilePath}\r\n")
            : SyntaxFactory.TriviaList();

        var newBody = SyntaxFactory.Block(
            SyntaxFactory.Token(SyntaxKind.OpenBraceToken)
                .WithLeadingTrivia(SyntaxFactory.CarriageReturnLineFeed)
                .WithTrailingTrivia(SyntaxFactory.CarriageReturnLineFeed),
            SyntaxFactory.List<StatementSyntax>([enterStatement, tryStatement]),
            SyntaxFactory.Token(SyntaxKind.CloseBraceToken)
                .WithLeadingTrivia(closeBraceLeading)
                .WithTrailingTrivia(node.GetTrailingTrivia()));

        RewrittenCount++;

        return node
            .WithBody(newBody)
            .WithExpressionBody(null)
            .WithSemicolonToken(default);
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

    private static string PickUniqueIdentifier(HashSet<string> existing, string baseName)
    {
        if (!existing.Contains(baseName))
        {
            existing.Add(baseName);
            return baseName;
        }

        var index = 1;
        while (existing.Contains($"{baseName}_{index}"))
        {
            index++;
        }

        var chosen = $"{baseName}_{index}";
        existing.Add(chosen);
        return chosen;
    }
}
