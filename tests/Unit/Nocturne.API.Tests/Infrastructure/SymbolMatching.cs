using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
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

    private static readonly ConditionalWeakTable<CSharpCompilation, ConcurrentDictionary<string, IReadOnlySet<string>>> Spellings = new();

    /// <summary>
    /// The names of <paramref name="source"/> that bind to member <paramref name="member"/> of the type
    /// <paramref name="typeName"/>, or to the member of a type that implements it: a call, a conditional
    /// call, a method group passed on, a property or constant read, however the type is qualified or
    /// imported. A name of that spelling the model cannot bind is reported apart. A source that does not
    /// write the member's name is not read, since no spelling of the type changes it.
    /// </summary>
    public static Reached Reaching(this CSharpCompilation compilation, SourceFile source, string typeName, string member)
    {
        if (!source.Text.Contains(member, StringComparison.Ordinal))
            return Reached.None;

        var model = compilation.GetSemanticModel(source.Tree);
        var nodes = new List<SyntaxNode>();
        var unbound = new List<SyntaxNode>();

        foreach (var name in source.Tree.GetRoot().DescendantNodes().OfType<SimpleNameSyntax>().Where(name => name.Identifier.ValueText == member))
        {
            if (model.BoundLoosely(name) is not { } symbol)
                unbound.Add(name);
            else if (symbol.IsMember(typeName, member) || symbol.Implements(typeName, member))
                nodes.Add(name);
        }

        return new Reached(nodes, unbound);
    }

    /// <summary>
    /// The creations in <paramref name="source"/> of the type <paramref name="typeName"/>: <c>new T(...)</c>,
    /// a target-typed <c>new(...)</c>, and either through an alias. A source that writes neither the type's
    /// name, an alias to it nor <c>new(</c> is not read.
    /// </summary>
    public static Reached Constructing(this CSharpCompilation compilation, SourceFile source, string typeName)
    {
        var spellings = compilation.SpellingsOf([typeName]);
        if (!source.Text.Contains("new(", StringComparison.Ordinal) && !spellings.Any(spelling => source.Text.Contains(spelling, StringComparison.Ordinal)))
            return Reached.None;

        var model = compilation.GetSemanticModel(source.Tree);
        var nodes = new List<SyntaxNode>();
        var unbound = new List<SyntaxNode>();

        foreach (var creation in source.Tree.GetRoot().DescendantNodes().OfType<BaseObjectCreationExpressionSyntax>())
        {
            var type = model.GetTypeInfo(creation).Type;
            if (type is { TypeKind: not TypeKind.Error })
            {
                if (type.OriginalDefinition.ToDisplayString() == typeName)
                    nodes.Add(creation);
            }
            else if (creation is ObjectCreationExpressionSyntax written && spellings.Contains(LastName(written.Type)))
            {
                unbound.Add(creation);
            }
        }

        return new Reached(nodes, unbound);
    }

    /// <summary>
    /// The names of <paramref name="source"/> that bind to one of <paramref name="typeNames"/>, written as
    /// the type or through an alias to it, which may be declared in any file. A name of one of those
    /// spellings the model cannot bind is reported apart. A source that writes none of the spellings is not read.
    /// </summary>
    public static Reached Naming(this CSharpCompilation compilation, SourceFile source, IReadOnlyCollection<string> typeNames)
    {
        var spellings = compilation.SpellingsOf(typeNames);
        if (!spellings.Any(spelling => source.Text.Contains(spelling, StringComparison.Ordinal)))
            return Reached.None;

        var model = compilation.GetSemanticModel(source.Tree);
        var nodes = new List<SyntaxNode>();
        var unbound = new List<SyntaxNode>();

        foreach (var name in source.Tree.GetRoot().DescendantNodes().OfType<SimpleNameSyntax>().Where(name => name.Parent is not NameEqualsSyntax && spellings.Contains(name.Identifier.ValueText)))
        {
            if (model.BoundLoosely(name) is not { } symbol)
                unbound.Add(name);
            else if (symbol is ITypeSymbol type && typeNames.Contains(type.OriginalDefinition.ToDisplayString()))
                nodes.Add(name);
        }

        return new Reached(nodes, unbound);
    }

    /// <summary>The simple name of each type, and every alias to one of them in the compilation's sources, local or global.</summary>
    private static IReadOnlySet<string> SpellingsOf(this CSharpCompilation compilation, IReadOnlyCollection<string> typeNames) =>
        Spellings.GetOrCreateValue(compilation).GetOrAdd(string.Join('|', typeNames), _ =>
        {
            var spellings = typeNames.Select(type => type[(type.LastIndexOf('.') + 1)..]).ToHashSet(StringComparer.Ordinal);

            foreach (var tree in compilation.SyntaxTrees)
            {
                var aliases = tree.GetRoot()
                    .DescendantNodes(node => node is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax)
                    .OfType<UsingDirectiveSyntax>()
                    .Where(directive => directive.Alias is not null && spellings.Any(spelling => directive.NamespaceOrType.ToString().Contains(spelling, StringComparison.Ordinal)))
                    .ToList();

                if (aliases.Count == 0)
                    continue;

                var model = compilation.GetSemanticModel(tree);
                foreach (var alias in aliases.Where(alias => model.GetSymbolInfo(alias.NamespaceOrType).Symbol is ITypeSymbol type && typeNames.Contains(type.OriginalDefinition.ToDisplayString())))
                    spellings.Add(alias.Alias!.Name.Identifier.ValueText);
            }

            return spellings;
        });

    private static string LastName(TypeSyntax type) => type switch
    {
        QualifiedNameSyntax qualified => LastName(qualified.Right),
        AliasQualifiedNameSyntax aliased => aliased.Name.Identifier.ValueText,
        SimpleNameSyntax simple => simple.Identifier.ValueText,
        _ => type.ToString(),
    };

    /// <summary>Whether <paramref name="symbol"/> is a member of a type that implements the member <paramref name="name"/> of the interface <paramref name="interfaceName"/>.</summary>
    private static bool Implements(this ISymbol symbol, string interfaceName, string name) =>
        symbol.ContainingType is { } type
        && type.AllInterfaces
            .Where(contract => contract.OriginalDefinition.ToDisplayString() == interfaceName)
            .SelectMany(contract => contract.OriginalDefinition.GetMembers(name))
            .Any(member => SymbolEqualityComparer.Default.Equals(type.OriginalDefinition.FindImplementationForInterfaceMember(member), symbol.OriginalDefinition));

    private static ISymbol? Overridden(ISymbol symbol) => symbol switch
    {
        IPropertySymbol property => property.OverriddenProperty,
        IMethodSymbol method => method.OverriddenMethod,
        _ => null,
    };
}

/// <summary>
/// The syntax nodes of one source that reach a symbol, and those of the spelling it looks for that the
/// model could not bind, so a guard asserts the second list is empty.
/// </summary>
internal sealed record Reached(IReadOnlyList<SyntaxNode> Nodes, IReadOnlyList<SyntaxNode> Unbound)
{
    public static Reached None { get; } = new([], []);

    /// <summary>The members around the nodes, each written <c>path: Type.Member</c> (<see cref="EnclosingMember"/>).</summary>
    public IEnumerable<string> Members(SourceFile source) => Of(Nodes, source);

    /// <summary>The members around the names the model could not bind.</summary>
    public IEnumerable<string> UnboundMembers(SourceFile source) => Of(Unbound, source);

    private static IEnumerable<string> Of(IEnumerable<SyntaxNode> nodes, SourceFile source) =>
        nodes.Select(EnclosingMember.Of).Distinct().Select(member => $"{source.Path}: {member}");
}
