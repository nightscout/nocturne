using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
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
        AliasesByCompilation.GetValue(compilation, static all => [.. GlobalAliasesOf(all)])
            .Where(alias => matches(alias.Target))
            .Select(alias => alias.Name)
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>The aliases of one compilation, read once: a scan asks for them at every file.</summary>
    private static readonly ConditionalWeakTable<CSharpCompilation, IReadOnlyList<(string Name, ISymbol Target)>> AliasesByCompilation = new();

    private static IEnumerable<(string Name, ISymbol Target)> GlobalAliasesOf(CSharpCompilation compilation) =>
        from tree in compilation.SyntaxTrees
        from directive in ((CompilationUnitSyntax)tree.GetRoot()).Usings
        where directive.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword) && directive.Alias is not null
        let alias = compilation.GetSemanticModel(tree).GetDeclaredSymbol(directive) as IAliasSymbol
        where alias is not null
        select (directive.Alias!.Name.Identifier.ValueText, (ISymbol)alias.Target);

    private static readonly HashSet<string> UnresolvedNameErrors =
        ["CS0103", "CS0104", "CS0117", "CS0121", "CS0122", "CS0229", "CS0234", "CS0246", "CS1061"];

    /// <summary>
    /// Whether the source can hold an identifier spelt as one of <paramref name="names"/>. One with a <c>\u</c>
    /// escape can spell any, since identifiers are compared by value.
    /// </summary>
    public static bool MayName(this SourceFile source, IEnumerable<string> names) => MayName(source.Text, names);

    /// <inheritdoc cref="MayName(SourceFile, IEnumerable{string})"/>
    public static bool MayName(string text, IEnumerable<string> names) =>
        names.Any(name => text.Contains(name, StringComparison.Ordinal))
        || text.Contains(@"\u", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether a name is the type a class derives from or implements, and not an argument to either.</summary>
    private static bool IsBaseType(this SimpleNameSyntax name)
    {
        SyntaxNode node = name;
        while (node.Parent is QualifiedNameSyntax qualified && qualified.Right == node || node.Parent is AliasQualifiedNameSyntax)
            node = node.Parent;

        return node.Parent is BaseTypeSyntax;
    }

    /// <summary>The expression a name stands for in code: the member access or binding it ends, or the name itself.</summary>
    public static ExpressionSyntax Operand(this SimpleNameSyntax name) => name.Parent switch
    {
        MemberAccessExpressionSyntax access when access.Name == name => access,
        MemberBindingExpressionSyntax binding when binding.Name == name => binding,
        _ => name,
    };

    /// <summary>The name <paramref name="call"/> calls, however its receiver is written, or null when it calls no name.</summary>
    public static string? CalledName(this InvocationExpressionSyntax call) => call.Expression switch
    {
        MemberAccessExpressionSyntax access => access.Name.Identifier.ValueText,
        MemberBindingExpressionSyntax binding => binding.Name.Identifier.ValueText,
        SimpleNameSyntax name => name.Identifier.ValueText,
        _ => null,
    };

    /// <summary>
    /// The members of <paramref name="source"/> that call, read or pass on as a method group a symbol
    /// <paramref name="matches"/> accepts, each written <c>path: Type.Member</c> (<see cref="EnclosingMember"/>),
    /// and the names spelt like one of <paramref name="names"/> that the model cannot bind. A member's
    /// name is written at every use, whatever spells its type (an alias, <c>using static</c>, a fully
    /// qualified name), so only the files that hold one of <paramref name="names"/> are bound.
    /// </summary>
    public static MemberUses MembersUsing(this CSharpCompilation compilation, SourceFile source, IReadOnlyCollection<string> names, Func<ISymbol, bool> matches) =>
        source.MayName(names)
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
    /// with <c>new</c>, a target-typed <c>new()</c> included, or copy one with <c>with</c>, however the
    /// type is spelt, and the creations the model cannot bind. A file can construct a type without
    /// spelling its name, so the caller chooses which trees to bind.
    /// </summary>
    public static MemberUses MembersConstructing(this CSharpCompilation compilation, SyntaxTree tree, Func<INamedTypeSymbol, bool> matches)
    {
        var uses = new MemberUses([], []);

        foreach (var (creation, type) in compilation.Creations(tree))
        {
            if (type is null)
                uses.Unbound.Add(Line(tree, creation));
            else if (matches(type))
                uses.Members.Add($"{tree.FilePath}: {EnclosingMember.Of(creation)}");
        }

        return uses.Distinct();
    }

    /// <summary><see cref="MembersConstructing(CSharpCompilation, SyntaxTree, Func{INamedTypeSymbol, bool})"/> of types the guard can name.</summary>
    public static MemberUses MembersConstructing(this CSharpCompilation compilation, SourceFile source, params Type[] types) =>
        compilation.MembersConstructing(source.Tree, constructed => types.Any(type => constructed.Is(type)));

    /// <summary>
    /// Each <c>new</c> and <c>with</c> of <paramref name="tree"/> with the type it makes, null when it does not
    /// bind. Kept for the life of the compilation, since each guard over who builds a row binds them all.
    /// A <c>new T()</c> of a type parameter makes whatever its caller names and is left out, as is one that does not
    /// bind in a tree <see cref="IsUnreferenced"/>.
    /// </summary>
    public static IReadOnlyList<(ExpressionSyntax Node, INamedTypeSymbol? Type)> Creations(this CSharpCompilation compilation, SyntaxTree tree) =>
        CreationsByCompilation.GetOrCreateValue(compilation).GetOrAdd(tree, key =>
        {
            var model = compilation.GetSemanticModel(key);
            return [.. key.GetRoot().DescendantNodes().Select(node => node switch
            {
                BaseObjectCreationExpressionSyntax creation when model.GetTypeInfo(creation).Type is not ITypeParameterSymbol =>
                    (creation, (model.BoundLoosely(creation) as IMethodSymbol)?.ContainingType),
                WithExpressionSyntax copy => ((ExpressionSyntax)copy, model.GetTypeInfo(copy).Type as INamedTypeSymbol),
                _ => ((ExpressionSyntax, INamedTypeSymbol?)?)null,
            })
            .OfType<(ExpressionSyntax, INamedTypeSymbol? Type)>()
            .Where(creation => creation.Type is not null || !IsUnreferenced(key))];
        });

    private static readonly string[] UnreferencedRoots =
        ["src/Aspire/Nocturne.Aspire.Host/", "src/Aspire/Nocturne.Aspire.Hosting/", "src/Desktop/", "src/Tv/Nocturne.Tv/", "src/Widgets/"];

    /// <summary>
    /// Whether <paramref name="tree"/> is code whose packages the compilation does not reference, so that a name in it
    /// may not bind: the Aspire app host and its resources, the Windows desktop apps and widgets, and what the TV app draws with. None of it uses
    /// a type of the API or the data projects.
    /// </summary>
    public static bool IsUnreferenced(SyntaxTree tree) =>
        UnreferencedRoots.Any(root => tree.FilePath.StartsWith(root, StringComparison.Ordinal));

    private static readonly ConditionalWeakTable<CSharpCompilation, ConcurrentDictionary<SyntaxTree, IReadOnlyList<(ExpressionSyntax, INamedTypeSymbol?)>>> CreationsByCompilation = new();

    /// <summary>
    /// The members of <paramref name="source"/> that write a property <paramref name="matches"/> accepts, spelt as
    /// one of <paramref name="names"/> (<see cref="IsWritten"/>, or an <c>ExecuteUpdate</c> setter that selects it), and
    /// the names the model cannot bind.
    /// </summary>
    /// <param name="creations">
    /// Whether the initializer of a row being created counts. A guard that leaves it out counts the row where it is added.
    /// </param>
    /// <param name="unboundReads">
    /// Whether an unbound name is reported where no write of it shows. A guard over names as common as <c>Id</c>
    /// leaves those out.
    /// </param>
    public static MemberUses MembersWriting(this CSharpCompilation compilation, SourceFile source, IReadOnlyCollection<string> names, Func<ISymbol, bool> matches, bool creations = true, bool unboundReads = true)
    {
        if (!source.MayName(names))
            return MemberUses.None;

        var model = compilation.GetSemanticModel(source.Tree);
        var uses = new MemberUses([], []);
        foreach (var name in source.Tree.GetRoot().DescendantNodes().OfType<SimpleNameSyntax>().Where(name => names.Contains(name.Identifier.ValueText)))
        {
            var target = name.Operand();
            var isWritten = (target.IsWritten() || target.IsSetPropertySelector(model)) && (creations || target.InitializedCreation() is null);

            if (model.BoundLoosely(name) is not { } symbol)
            {
                if (isWritten || unboundReads)
                    uses.Unbound.Add(Line(source.Tree, name));
            }
            else if (isWritten && matches(symbol))
                uses.Members.Add($"{source.Path}: {EnclosingMember.Of(name)}");
        }

        return uses.Distinct();
    }

    /// <summary>
    /// The members of <paramref name="source"/> that name one of <paramref name="types"/> as the type of a
    /// field, property, parameter or local, a type argument, a static receiver or in <c>nameof</c>, under its own
    /// name or an alias, or that import one with <c>using static</c>, and the names spelt like one that the model
    /// cannot bind. A type that implements one, naming it as its base, is counted only with
    /// <paramref name="bases"/>.
    /// </summary>
    /// <param name="describe">What to report of a use; <see cref="EnclosingMember.Of"/> when null.</param>
    public static MemberUses MembersNaming(this CSharpCompilation compilation, SourceFile source, IReadOnlyCollection<Type> types, Func<SyntaxNode, string>? describe = null, bool bases = false)
    {
        var full = types.Select(DisplayName).ToHashSet(StringComparer.Ordinal);
        bool IsNamed(ISymbol? symbol) => symbol is INamedTypeSymbol type && full.Contains(type.OriginalDefinition.ToDisplayString());

        var names = types.Select(type => type.Name).Concat(compilation.GlobalAliases(IsNamed)).ToHashSet(StringComparer.Ordinal);
        if (!source.MayName(names))
            return MemberUses.None;

        var model = compilation.GetSemanticModel(source.Tree);
        var root = source.Tree.GetRoot();
        names.UnionWith(root.DescendantNodes().OfType<UsingDirectiveSyntax>()
            .Where(directive => directive.Alias is not null && model.GetDeclaredSymbol(directive) is IAliasSymbol alias && IsNamed(alias.Target))
            .Select(directive => directive.Alias!.Name.Identifier.ValueText));

        var uses = new MemberUses([], []);
        foreach (var name in root.DescendantNodes().OfType<SimpleNameSyntax>()
                     .Where(name => names.Contains(name.Identifier.ValueText)
                         && (bases || !name.IsBaseType())
                         && name.FirstAncestorOrSelf<UsingDirectiveSyntax>() is null or { StaticKeyword.RawKind: (int)SyntaxKind.StaticKeyword }))
        {
            if (model.BoundLoosely(name) is not { } symbol)
                uses.Unbound.Add(Line(source.Tree, name));
            else if (IsNamed(symbol))
                uses.Members.Add($"{source.Path}: {(describe ?? EnclosingMember.Of)(name)}");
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
    /// The creation whose initializer assigns <paramref name="target"/>, or null when none does. A nested
    /// initializer (<c>new A { B = { C = 1 } }</c>) writes to an object that exists, so <c>C</c> has none.
    /// </summary>
    public static BaseObjectCreationExpressionSyntax? InitializedCreation(this ExpressionSyntax target) =>
        target.Parent is AssignmentExpressionSyntax { Parent: InitializerExpressionSyntax { Parent: BaseObjectCreationExpressionSyntax creation } } assignment
        && assignment.Left == target
            ? creation
            : null;

    /// <summary>
    /// Whether <paramref name="target"/> is the property a <c>SetProperty</c> setter of
    /// <c>ExecuteUpdate</c> selects: the body of its first lambda argument. A <c>SetProperty</c> the model
    /// cannot bind counts, since it may be that one.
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
            && (model.BoundLoosely(invocation) is { } method
                ? method.Name == "SetProperty" && method.ContainingNamespace.ToDisplayString().StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal)
                : invocation.CalledName() == "SetProperty");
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

    /// <summary><see cref="IsMember(ISymbol?, string, string)"/> of a type the guard can name.</summary>
    public static bool IsMember(this ISymbol? symbol, Type type, string name) => symbol.IsMember(DisplayName(type), name);

    /// <summary><see cref="IsMemberOrImplementation(ISymbol?, string, string)"/> of a type the guard can name.</summary>
    public static bool IsMemberOrImplementation(this ISymbol? symbol, Type type, string name) =>
        symbol.IsMemberOrImplementation(DisplayName(type), name);

    /// <summary>Whether <paramref name="symbol"/> is <paramref name="type"/>, which is not generic.</summary>
    public static bool Is(this ITypeSymbol? symbol, Type type) => symbol?.WithNullableAnnotation(NullableAnnotation.None).ToDisplayString() == DisplayName(type);

    /// <summary>The name <see cref="ISymbol.ToDisplayString"/> gives a type that is not generic.</summary>
    private static string DisplayName(Type type) => type.FullName!.Replace('+', '.');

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
