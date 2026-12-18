using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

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

    /// <summary>
    /// The diagnostics that say a name in <paramref name="tree"/> did not resolve: missing, inaccessible
    /// or ambiguous. A guard that judges every reference in a file reports these as its unbound list.
    /// </summary>
    public static IEnumerable<string> Unresolved(this CSharpCompilation compilation, SyntaxTree tree, TextSpan? within = null) =>
        compilation.GetSemanticModel(tree).GetDiagnostics(within)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error && UnresolvedNameErrors.Contains(diagnostic.Id))
            .Select(diagnostic => $"{tree.FilePath}:{diagnostic.Location.GetLineSpan().StartLinePosition.Line + 1}: {diagnostic.GetMessage()}");

    /// <summary>
    /// The names <c>global using</c> aliases anywhere in <paramref name="compilation"/> give a symbol
    /// <paramref name="matches"/> admits. A file can reach such a symbol through one of them without
    /// spelling the symbol's own name, so a guard that skips files by their text admits these too.
    /// </summary>
    public static IReadOnlySet<string> GlobalAliases(this CSharpCompilation compilation, Func<ISymbol, bool> matches) =>
        compilation.SyntaxTrees
            .SelectMany(tree => ((CompilationUnitSyntax)tree.GetRoot()).Usings
                .Where(directive => directive.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword) && directive.Alias is not null)
                .Where(directive => compilation.GetSemanticModel(tree).GetDeclaredSymbol(directive) is IAliasSymbol alias && matches(alias.Target))
                .Select(directive => directive.Alias!.Name.Identifier.ValueText))
            .ToHashSet(StringComparer.Ordinal);

    private static readonly HashSet<string> UnresolvedNameErrors =
        ["CS0103", "CS0104", "CS0117", "CS0121", "CS0122", "CS0229", "CS0234", "CS0246", "CS1061"];

    /// <summary>The expression a name stands for in code: the member access or binding it ends, or the name itself.</summary>
    public static ExpressionSyntax Operand(this SimpleNameSyntax name) => name.Parent switch
    {
        MemberAccessExpressionSyntax access when access.Name == name => access,
        MemberBindingExpressionSyntax binding when binding.Name == name => binding,
        _ => name,
    };

    /// <summary>
    /// The members of <paramref name="source"/> that call, read or pass on as a method group a symbol
    /// <paramref name="matches"/> accepts, each written <c>path: Type.Member</c> (<see cref="EnclosingMember"/>),
    /// and the names spelt like one of <paramref name="names"/> that the model cannot bind. A member's
    /// name is written at every use, whatever spells its type (an alias, <c>using static</c>, a fully
    /// qualified name), so only the files that hold one of <paramref name="names"/> are bound.
    /// </summary>
    public static MemberUses MembersUsing(this CSharpCompilation compilation, SourceFile source, IReadOnlyCollection<string> names, Func<ISymbol, bool> matches) =>
        names.Any(name => source.Text.Contains(name, StringComparison.Ordinal))
            ? compilation.MembersUsing(source.Tree, names, matches)
            : MemberUses.None;

    /// <inheritdoc cref="MembersUsing(CSharpCompilation, SourceFile, IReadOnlyCollection{string}, Func{ISymbol, bool})"/>
    public static MemberUses MembersUsing(this CSharpCompilation compilation, SyntaxTree tree, IReadOnlyCollection<string> names, Func<ISymbol, bool> matches)
    {
        var model = compilation.GetSemanticModel(tree);
        var uses = new MemberUses([], []);

        foreach (var name in tree.GetRoot().DescendantNodes().OfType<SimpleNameSyntax>().Where(name => names.Contains(name.Identifier.ValueText)))
        {
            if (model.BoundLoosely(name) is not { } symbol)
                uses.Unbound.Add(Line(tree, name));
            else if (matches(symbol))
                uses.Members.Add($"{tree.FilePath}: {EnclosingMember.Of(name)}");
        }

        return uses.Distinct();
    }

    /// <summary>
    /// The members of <paramref name="tree"/> that construct a type <paramref name="matches"/> accepts
    /// with <c>new</c>, a target-typed <c>new()</c> included, however the type is spelt, and the
    /// creations the model cannot bind. A file can construct a type without spelling its name, so the
    /// caller chooses which trees to bind.
    /// </summary>
    public static MemberUses MembersConstructing(this CSharpCompilation compilation, SyntaxTree tree, Func<INamedTypeSymbol, bool> matches)
    {
        var model = compilation.GetSemanticModel(tree);
        var uses = new MemberUses([], []);

        foreach (var creation in tree.GetRoot().DescendantNodes().OfType<BaseObjectCreationExpressionSyntax>())
        {
            if (model.BoundLoosely(creation) is not IMethodSymbol constructor)
                uses.Unbound.Add(Line(tree, creation));
            else if (matches(constructor.ContainingType))
                uses.Members.Add($"{tree.FilePath}: {EnclosingMember.Of(creation)}");
        }

        return uses.Distinct();
    }

    private static string Line(SyntaxTree tree, SyntaxNode node) =>
        $"{tree.FilePath}:{node.GetLocation().GetLineSpan().StartLinePosition.Line + 1}: {node}";

    /// <summary>
    /// Whether <paramref name="symbol"/> is the member <paramref name="name"/> of the type
    /// <paramref name="typeName"/>, or a member of that name in a type that implements it: a call
    /// through the implementation is a call of the interface's member.
    /// </summary>
    public static bool IsMemberOrImplementation(this ISymbol? symbol, string typeName, string name) =>
        symbol is { ContainingType: { } type } && symbol.Name == name
        && type.AllInterfaces.Prepend(type).Any(candidate => candidate.OriginalDefinition.ToDisplayString() == typeName);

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

/// <summary>What <see cref="SymbolMatching.MembersUsing(CSharpCompilation, SyntaxTree, IReadOnlyCollection{string}, Func{ISymbol, bool})"/> found in a source.</summary>
internal sealed record MemberUses(List<string> Members, List<string> Unbound)
{
    public static MemberUses None => new([], []);

    public MemberUses Distinct() => new([.. Members.Distinct()], Unbound);

    public static MemberUses Of(IEnumerable<MemberUses> uses)
    {
        var all = uses.ToList();
        return new([.. all.SelectMany(use => use.Members).Distinct()], [.. all.SelectMany(use => use.Unbound)]);
    }
}
