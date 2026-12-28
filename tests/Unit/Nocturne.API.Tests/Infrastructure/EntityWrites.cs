using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// The EF writes a source makes to the rows of one entity or a few, by what the model binds and not by
/// the names of the sets: for the guards that pin who may write a table.
/// </summary>
/// <remarks>
/// Not seen: a write that names the column by string or through the change tracker's values
/// (<c>CurrentValues.SetValues</c>), a navigation written through a local (<c>var links = member.MemberRoles;
/// links.Clear();</c>), an entity passed as <c>object</c> with no conversion in sight, reflection, and
/// SQL, which <see cref="SqlLiterals"/> reads.
/// </remarks>
internal sealed class EntityWrites(params Type[] entities)
{
    private const string EntityFramework = "Microsoft.EntityFrameworkCore";

    private static readonly string[] BulkMethods = ["ExecuteUpdate", "ExecuteUpdateAsync", "ExecuteDelete", "ExecuteDeleteAsync"];

    private static readonly string[] Adds = ["Add", "AddAsync", "AddRange", "AddRangeAsync", "Attach", "AttachRange", "Update", "UpdateRange"];

    private static readonly string[] CollectionWrites =
        ["Add", "AddRange", "Insert", "InsertRange", "Remove", "RemoveAll", "RemoveAt", "RemoveRange", "RemoveWhere", "Clear"];

    private readonly HashSet<string> _entities = [.. entities.Select(entity => entity.FullName!)];

    /// <summary>
    /// A row put into the context: through its set, the context itself or a navigation. A row attached or
    /// updated is one too, since EF inserts one that has no key.
    /// </summary>
    public bool IsAdd(SemanticModel model, InvocationExpressionSyntax call) =>
        model.BoundLoosely(call) is IMethodSymbol method && Adds.Contains(method.Name) && IsRowCall(model, call, method);

    /// <summary>A row added, attached, updated or removed, one by one or in bulk.</summary>
    public bool IsRowWrite(SemanticModel model, InvocationExpressionSyntax call) =>
        model.BoundLoosely(call) is IMethodSymbol method
        && (IsRowCall(model, call, method) && CollectionWrites.Concat(Adds).Contains(method.Name)
            || BulkMethods.Contains(method.Name) && IsInEntityFramework(method.ContainingType) && method.TypeArguments.Any(Holds));

    /// <summary>
    /// An assignment of <c>EntityEntry.State</c> or a <c>PropertyEntry.CurrentValue</c> of one of the
    /// entities, or of a navigation of another entity that holds them.
    /// </summary>
    public bool IsTrackedWrite(SemanticModel model, AssignmentExpressionSyntax assignment)
    {
        if (model.BoundLoosely(assignment.Left) is not IPropertySymbol property)
            return false;

        if (property.Name is "State" or "CurrentValue" && IsInEntityFramework(property.ContainingType))
        {
            return property.ContainingType.TypeArguments.Any(Holds)
                || assignment.Left is MemberAccessExpressionSyntax { Expression: var entry }
                    && (model.GetTypeInfo(entry).Type is INamedTypeSymbol { TypeArguments: var arguments } && arguments.Any(Holds)
                        || entry is InvocationExpressionSyntax { ArgumentList.Arguments: [var row] } && Holds(model.GetTypeInfo(row.Expression).Type));
        }

        return assignment.Parent is not InitializerExpressionSyntax && IsNavigation(property);
    }

    /// <summary>
    /// The calls spelt as a row write, and the assignments of <c>State</c> or <c>CurrentValue</c>, under
    /// <paramref name="node"/> that the model cannot bind: such a one may write one of the entities, so a guard
    /// reports it.
    /// </summary>
    public static IEnumerable<string> Unbound(SemanticModel model, SyntaxNode node) => node.DescendantNodes()
        .Where(candidate => candidate switch
        {
            InvocationExpressionSyntax call => NameOf(call.Expression) is { } name
                && (Adds.Contains(name) || CollectionWrites.Contains(name) || BulkMethods.Contains(name))
                && model.GetSymbolInfo(call) is { Symbol: null, CandidateSymbols: var candidates }
                && candidates.Length != 1,
            AssignmentExpressionSyntax { Left: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "State" or "CurrentValue" } target } =>
                model.BoundLoosely(target) is null,
            _ => false,
        })
        .Select(candidate => $"{candidate.SyntaxTree.FilePath}: {EnclosingMember.Of(candidate)}");

    private static string? NameOf(ExpressionSyntax called) => called switch
    {
        MemberAccessExpressionSyntax access => access.Name.Identifier.ValueText,
        MemberBindingExpressionSyntax binding => binding.Name.Identifier.ValueText,
        SimpleNameSyntax name => name.Identifier.ValueText,
        _ => null,
    };

    /// <summary>Whether <paramref name="type"/> is one of the entities, or a sequence, array, pair or anonymous type that carries one.</summary>
    public bool Holds(ITypeSymbol? type) => type switch
    {
        null => false,
        IArrayTypeSymbol array => Holds(array.ElementType),
        INamedTypeSymbol { IsAnonymousType: true } anonymous => anonymous.GetMembers().OfType<IPropertySymbol>().Any(member => Holds(member.Type)),
        INamedTypeSymbol named => Is(named) || named.TypeArguments.Any(Holds),
        _ => false,
    };

    /// <summary>Whether <paramref name="type"/> is one of the entities itself.</summary>
    public bool Is(ITypeSymbol? type) => type is not null && _entities.Contains(type.WithNullableAnnotation(NullableAnnotation.None).ToDisplayString());

    private bool IsNavigation(IPropertySymbol property) =>
        Holds(property.Type) && property.ContainingType.ContainingNamespace.ToDisplayString().StartsWith("Nocturne.Infrastructure.Data.Entities", StringComparison.Ordinal);

    private bool IsRowCall(SemanticModel model, InvocationExpressionSyntax call, IMethodSymbol method)
    {
        if (IsInEntityFramework(method.ContainingType) || method.ContainingType.IsOrDerivesFrom(EntityFramework + ".DbContext"))
        {
            return method.ContainingType.TypeArguments.Any(Holds)
                || method.TypeArguments.Any(Holds)
                || call.ArgumentList.Arguments.Any(argument => Holds(model.GetTypeInfo(argument.Expression).Type));
        }

        return Receiver(call) is { } receiver && model.BoundLoosely(receiver) is IPropertySymbol navigation && IsNavigation(navigation);
    }

    private static ExpressionSyntax? Receiver(InvocationExpressionSyntax call) => call.Expression switch
    {
        MemberAccessExpressionSyntax access => Unsuppressed(access.Expression),
        MemberBindingExpressionSyntax binding => binding.FirstAncestorOrSelf<ConditionalAccessExpressionSyntax>()?.Expression,
        _ => null,
    };

    private static ExpressionSyntax Unsuppressed(ExpressionSyntax expression) => expression switch
    {
        PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression } suppressed => Unsuppressed(suppressed.Operand),
        ParenthesizedExpressionSyntax parenthesized => Unsuppressed(parenthesized.Expression),
        _ => expression,
    };

    private static bool IsInEntityFramework(INamedTypeSymbol type) =>
        type.ContainingNamespace.ToDisplayString().StartsWith(EntityFramework, StringComparison.Ordinal);
}
