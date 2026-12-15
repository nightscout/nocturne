using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>What a guard asks of a bound symbol, so the question is the same wherever it is spelt.</summary>
internal static class SymbolMatching
{
    /// <summary>The symbol the model binds <paramref name="node"/> to, or null when it binds to none or to an ambiguity.</summary>
    public static ISymbol? Bound(this SemanticModel model, SyntaxNode node) => model.GetSymbolInfo(node).Symbol;

    /// <summary>
    /// The symbol the model binds <paramref name="node"/> to, or its only candidate when the arguments
    /// do not fit: a call that names a method is still a call of it.
    /// </summary>
    public static ISymbol? BoundLoosely(this SemanticModel model, SyntaxNode node)
    {
        var info = model.GetSymbolInfo(node);
        return info.Symbol ?? (info.CandidateSymbols.Length == 1 ? info.CandidateSymbols[0] : null);
    }

    /// <summary>The expression a name stands for in code: the member access or binding it ends, or the name itself.</summary>
    public static ExpressionSyntax Operand(this SimpleNameSyntax name) => name.Parent switch
    {
        MemberAccessExpressionSyntax access when access.Name == name => access,
        MemberBindingExpressionSyntax binding when binding.Name == name => binding,
        _ => name,
    };

    /// <summary>
    /// Whether <paramref name="target"/> is assigned: the left side of any assignment (compound, in an
    /// initializer, null-conditional), a deconstruction target, an increment or decrement operand, or a
    /// <c>ref</c> or <c>out</c> argument.
    /// </summary>
    public static bool IsWritten(this ExpressionSyntax target)
    {
        var node = target;
        while (node.Parent is ParenthesizedExpressionSyntax parent)
            node = parent;

        return node.Parent switch
        {
            AssignmentExpressionSyntax assignment => assignment.Left == node,
            ArgumentSyntax { Parent: TupleExpressionSyntax tuple } => tuple.IsWritten(),
            ArgumentSyntax argument => argument.RefKindKeyword.IsKind(SyntaxKind.RefKeyword) || argument.RefKindKeyword.IsKind(SyntaxKind.OutKeyword),
            PrefixUnaryExpressionSyntax unary => unary.Kind() is SyntaxKind.PreIncrementExpression or SyntaxKind.PreDecrementExpression,
            PostfixUnaryExpressionSyntax unary => unary.Kind() is SyntaxKind.PostIncrementExpression or SyntaxKind.PostDecrementExpression,
            _ => false,
        };
    }

    /// <summary>
    /// Whether <paramref name="target"/> is the property a <c>SetProperty</c> setter of
    /// <c>ExecuteUpdate</c> selects: the body of its first lambda argument.
    /// </summary>
    public static bool IsSetPropertySelector(this ExpressionSyntax target, SemanticModel model)
    {
        var node = target;
        while (node.Parent is PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression } or ParenthesizedExpressionSyntax)
            node = (ExpressionSyntax)node.Parent;

        return node.Parent is LambdaExpressionSyntax lambda
            && lambda.Body == node
            && lambda.Parent is ArgumentSyntax { Parent: ArgumentListSyntax { Arguments: var arguments, Parent: InvocationExpressionSyntax invocation } }
            && arguments[0].Expression == lambda
            && model.BoundLoosely(invocation) is IMethodSymbol { Name: "SetProperty" } method
            && method.ContainingNamespace.ToDisplayString().StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal);
    }

    /// <summary>Whether <paramref name="symbol"/> is a member called <paramref name="name"/> of a type in a namespace under <paramref name="namespacePrefix"/>.</summary>
    public static bool IsMemberInNamespace(this ISymbol? symbol, string namespacePrefix, string name) =>
        symbol is { ContainingType: { } type } && symbol.Name == name
        && type.ContainingNamespace.ToDisplayString().StartsWith(namespacePrefix, StringComparison.Ordinal);

    /// <summary>Whether <paramref name="type"/> is, or derives from, the type with this metadata name.</summary>
    public static bool IsOrDerivesFrom(this ITypeSymbol? type, string metadataName)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (current.OriginalDefinition.ToDisplayString() == metadataName)
                return true;
        }

        return false;
    }

    /// <summary>
    /// Whether <paramref name="symbol"/> is the member <paramref name="name"/> of the type
    /// <paramref name="typeName"/>, or an override of it, whichever type declares the override.
    /// </summary>
    public static bool IsMember(this ISymbol? symbol, string typeName, string name)
    {
        for (var current = symbol; current is not null; current = Overridden(current))
        {
            if (current.Name == name && current.ContainingType?.OriginalDefinition.ToDisplayString() == typeName)
                return true;
        }

        return false;
    }

    private static ISymbol? Overridden(ISymbol symbol) => symbol switch
    {
        IPropertySymbol property => property.OverriddenProperty,
        IMethodSymbol method => method.OverriddenMethod,
        _ => null,
    };
}
