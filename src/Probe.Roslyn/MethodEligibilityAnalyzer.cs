using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Probe.Core.Planning;

namespace Probe.Roslyn;

public sealed record MethodEligibility(
    bool Instrumentable,
    string? SkipReasonCode,
    string? SkipReason,
    List<string> AvailableProbeTypes);

public static class MethodEligibilityAnalyzer
{
    private const string CompilerGeneratedAttributeName = "System.Runtime.CompilerServices.CompilerGeneratedAttribute";

    public static MethodEligibility Analyze(MethodDeclarationSyntax method, SemanticModel semanticModel)
    {
        var available = DiscoverAvailableProbeTypes(method);

        if (method.Body is null && method.ExpressionBody is null)
        {
            return new MethodEligibility(false, "NoBody", "Method has no executable body (abstract, extern, interface, or partial declaration).", available);
        }

        var symbol = semanticModel.GetDeclaredSymbol(method);
        if (symbol is null)
        {
            return new MethodEligibility(false, "UnresolvedSymbol", "Roslyn semantic model could not resolve method symbol.", available);
        }

        if (IsCompilerGenerated(symbol) || (symbol.ContainingType is not null && IsCompilerGenerated(symbol.ContainingType)))
        {
            return new MethodEligibility(false, "CompilerGenerated", "Compiler-generated methods are skipped.", available);
        }

        if (ContainsExistingProbeScope(method))
        {
            return new MethodEligibility(false, "AlreadyInstrumented", "Method already contains ProbeScope instrumentation.", available);
        }

        if (HasUnsafeContext(method, symbol))
        {
            return new MethodEligibility(false, "UnsafeCode", "Unsafe methods, pointer signatures, or unsafe blocks are skipped.", available);
        }

        if (symbol.ReturnsByRef || symbol.ReturnsByRefReadonly)
        {
            return new MethodEligibility(false, "RefReturn", "Methods with ref or ref readonly returns are skipped.", available);
        }

        if (IsRefStructInvolved(symbol))
        {
            return new MethodEligibility(false, "RefStruct", "Methods on ref structs or returning/accepting ref struct types are skipped.", available);
        }

        if (symbol.IsAsync && symbol.ReturnsVoid)
        {
            return new MethodEligibility(false, "AsyncVoid", "async void methods are skipped because their lifetime cannot be safely tracked without altering exception semantics.", available);
        }

        if (ContainsDirectYield(method))
        {
            var code = symbol.IsAsync ? "AsyncIterator" : "Iterator";
            var msg = symbol.IsAsync
                ? "Async iterator methods (IAsyncEnumerable / yield) are skipped."
                : "Iterator methods (yield return / yield break) are skipped.";
            return new MethodEligibility(false, code, msg, available);
        }

        if (IsAsyncIteratorReturnType(symbol.ReturnType))
        {
            return new MethodEligibility(false, "AsyncIterator", "Methods returning IAsyncEnumerable/IAsyncEnumerator are skipped.", available);
        }

        if (ContainsDirectGoto(method))
        {
            return new MethodEligibility(false, "GotoControlFlow", "Methods with goto control flow are skipped.", available);
        }

        if (!symbol.IsAsync && IsValueTaskType(symbol.ReturnType))
        {
            return new MethodEligibility(false, "NonAsyncValueTaskPassThrough", "Non-async ValueTask/ValueTask<T>-returning pass-through methods are skipped to avoid misleading timings or double consumption.", available);
        }

        if (!symbol.IsAsync && IsTaskType(symbol.ReturnType))
        {
            return new MethodEligibility(false, "NonAsyncTaskPassThrough", "Non-async Task/Task<T>-returning pass-through methods are skipped in Phase 1 to avoid measuring only synchronous task creation.", available);
        }

        if (method.Body is null && method.ExpressionBody is not null && symbol.ReturnType.TypeKind == TypeKind.Error)
        {
            return new MethodEligibility(false, "UnresolvedReturnType", "Expression-bodied method return type could not be resolved semantically.", available);
        }

        return new MethodEligibility(true, null, null, available);
    }

    public static List<string> DiscoverAvailableProbeTypes(MethodDeclarationSyntax method)
    {
        var list = new List<string>();
        SyntaxNode? root = (SyntaxNode?)method.Body ?? method.ExpressionBody;
        if (root is null)
        {
            return list;
        }

        var descendants = DescendDirectMethodNodes(root).ToList();
        if (descendants.OfType<AwaitExpressionSyntax>().Any())
        {
            list.Add(ProbeKindNames.Await);
        }
        if (descendants.OfType<InvocationExpressionSyntax>().Any())
        {
            list.Add(ProbeKindNames.Invocation);
        }
        if (descendants.Any(n => n is ForStatementSyntax or ForEachStatementSyntax or WhileStatementSyntax or DoStatementSyntax))
        {
            list.Add(ProbeKindNames.Loop);
        }
        if (descendants.Any(n => n is IfStatementSyntax or SwitchStatementSyntax or SwitchExpressionSyntax or ConditionalExpressionSyntax))
        {
            list.Add(ProbeKindNames.Branch);
        }
        if (method.Body is { Statements.Count: > 0 })
        {
            list.Add(ProbeKindNames.Statement);
            list.Add(ProbeKindNames.Block);
        }

        return list;
    }

    public static bool IsNonGenericTaskOrValueTask(ITypeSymbol returnType)
    {
        if (returnType is not INamedTypeSymbol named || named.IsGenericType)
        {
            return false;
        }

        var full = named.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        return full is "global::System.Threading.Tasks.Task" or "global::System.Threading.Tasks.ValueTask";
    }

    private static bool IsTaskType(ITypeSymbol type)
    {
        if (type is not INamedTypeSymbol named)
        {
            return false;
        }

        var ns = named.ContainingNamespace?.ToDisplayString();
        return ns == "System.Threading.Tasks" && named.Name == "Task";
    }

    private static bool IsValueTaskType(ITypeSymbol type)
    {
        if (type is not INamedTypeSymbol named)
        {
            return false;
        }

        var ns = named.ContainingNamespace?.ToDisplayString();
        return ns == "System.Threading.Tasks" && named.Name == "ValueTask";
    }

    private static bool IsAsyncIteratorReturnType(ITypeSymbol type)
    {
        if (type is not INamedTypeSymbol named)
        {
            return false;
        }

        var ns = named.ContainingNamespace?.ToDisplayString();
        return ns == "System.Collections.Generic" && named.Name is "IAsyncEnumerable" or "IAsyncEnumerator";
    }

    private static bool IsCompilerGenerated(ISymbol symbol) =>
        symbol.GetAttributes().Any(a =>
            a.AttributeClass?.ToDisplayString() == CompilerGeneratedAttributeName);

    private static bool ContainsExistingProbeScope(MethodDeclarationSyntax method)
    {
        SyntaxNode? root = (SyntaxNode?)method.Body ?? method.ExpressionBody;
        if (root is null)
        {
            return false;
        }

        return root.DescendantNodes()
            .OfType<MemberAccessExpressionSyntax>()
            .Any(m => m.Name.Identifier.ValueText == "Enter" &&
                      m.Expression.ToString().Contains("ProbeScope", StringComparison.Ordinal));
    }

    private static bool HasUnsafeContext(MethodDeclarationSyntax method, IMethodSymbol symbol)
    {
        if (method.Modifiers.Any(m => m.IsKind(SyntaxKind.UnsafeKeyword)))
        {
            return true;
        }

        if (method.Ancestors().OfType<TypeDeclarationSyntax>().Any(t => t.Modifiers.Any(m => m.IsKind(SyntaxKind.UnsafeKeyword))))
        {
            return true;
        }

        if (symbol.ReturnType.TypeKind is TypeKind.Pointer or TypeKind.FunctionPointer)
        {
            return true;
        }

        if (symbol.Parameters.Any(p => p.Type.TypeKind is TypeKind.Pointer or TypeKind.FunctionPointer))
        {
            return true;
        }

        SyntaxNode? root = (SyntaxNode?)method.Body ?? method.ExpressionBody;
        if (root is not null && DescendDirectMethodNodes(root).OfType<UnsafeStatementSyntax>().Any())
        {
            return true;
        }

        return false;
    }

    private static bool IsRefStructInvolved(IMethodSymbol symbol)
    {
        if (symbol.ContainingType?.IsRefLikeType == true)
        {
            return true;
        }

        if (symbol.ReturnType.IsRefLikeType)
        {
            return true;
        }

        return symbol.Parameters.Any(p => p.Type.IsRefLikeType);
    }

    private static bool ContainsDirectYield(MethodDeclarationSyntax method)
    {
        if (method.Body is null)
        {
            return false;
        }

        return DescendDirectMethodNodes(method.Body).OfType<YieldStatementSyntax>().Any();
    }

    private static bool ContainsDirectGoto(MethodDeclarationSyntax method)
    {
        if (method.Body is null)
        {
            return false;
        }

        return DescendDirectMethodNodes(method.Body).OfType<GotoStatementSyntax>().Any();
    }

    private static IEnumerable<SyntaxNode> DescendDirectMethodNodes(SyntaxNode root)
    {
        return root.DescendantNodes(n =>
            n is not LocalFunctionStatementSyntax &&
            n is not AnonymousFunctionExpressionSyntax);
    }
}
