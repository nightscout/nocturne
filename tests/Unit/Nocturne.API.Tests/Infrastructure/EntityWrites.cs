using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>What a write does to a row. A <see cref="Change"/> reaches a tracked row, a <see cref="BulkChange"/> stored ones.</summary>
internal enum RowWrite
{
    Add,
    Change,
    BulkChange,
    Remove,

    /// <summary>A row the context stops tracking, or keeps as it is stored.</summary>
    Release,
}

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

    private static readonly Dictionary<string, RowWrite> BulkMethods = new()
    {
        ["ExecuteUpdate"] = RowWrite.BulkChange,
        ["ExecuteUpdateAsync"] = RowWrite.BulkChange,
        ["ExecuteDelete"] = RowWrite.Remove,
        ["ExecuteDeleteAsync"] = RowWrite.Remove,
    };

    private static readonly Dictionary<string, RowWrite> RowMethods = new()
    {
        ["Add"] = RowWrite.Add,
        ["AddAsync"] = RowWrite.Add,
        ["AddRange"] = RowWrite.Add,
        ["AddRangeAsync"] = RowWrite.Add,
        ["Attach"] = RowWrite.Add,
        ["AttachRange"] = RowWrite.Add,
        ["Insert"] = RowWrite.Add,
        ["InsertRange"] = RowWrite.Add,
        ["Update"] = RowWrite.Change,
        ["UpdateRange"] = RowWrite.Change,
        ["Remove"] = RowWrite.Remove,
        ["RemoveAll"] = RowWrite.Remove,
        ["RemoveAt"] = RowWrite.Remove,
        ["RemoveRange"] = RowWrite.Remove,
        ["RemoveWhere"] = RowWrite.Remove,
        ["Clear"] = RowWrite.Remove,
    };

    private readonly HashSet<string> _entities = [.. entities.Select(entity => entity.FullName!)];

    /// <summary>
    /// A row put into the context: through its set, the context itself or a navigation. A row attached or
    /// updated is one too, since EF inserts one that has no key.
    /// </summary>
    public bool IsAdd(SemanticModel model, InvocationExpressionSyntax call) =>
        RowWriteOf(model, call) is RowWrite.Add or RowWrite.Change;

    /// <summary>A row added, attached, updated or removed, one by one or in bulk.</summary>
    public bool IsRowWrite(SemanticModel model, InvocationExpressionSyntax call) => RowWriteOf(model, call) is not null;

    /// <summary>The write <paramref name="call"/> makes to a row (<see cref="IsRowWrite"/>), or null when it makes none.</summary>
    public RowWrite? RowWriteOf(SemanticModel model, InvocationExpressionSyntax call)
    {
        if (model.BoundLoosely(call) is not IMethodSymbol method)
            return null;

        if (RowMethods.TryGetValue(method.Name, out var row))
            return IsRowCall(model, call, method) ? row : null;

        return BulkMethods.TryGetValue(method.Name, out var bulk) && method.TypeArguments.Any(Holds)
            ? bulk
            : null;
    }

    /// <summary>
    /// An assignment of <c>EntityEntry.State</c> or a <c>PropertyEntry.CurrentValue</c> of one of the
    /// entities, or of a navigation of another entity that holds them.
    /// </summary>
    public bool IsTrackedWrite(SemanticModel model, AssignmentExpressionSyntax assignment) => TrackedWriteOf(model, assignment) is not null;

    /// <summary>The write <paramref name="assignment"/> makes (<see cref="IsTrackedWrite"/>), or null when it makes none.</summary>
    public RowWrite? TrackedWriteOf(SemanticModel model, AssignmentExpressionSyntax assignment)
    {
        if (model.BoundLoosely(assignment.Left) is not IPropertySymbol property)
            return null;

        if (property.Name is "State" or "CurrentValue" && IsInEntityFramework(property.ContainingType))
        {
            var isOfARow = property.ContainingType.TypeArguments.Any(Holds)
                || assignment.Left is MemberAccessExpressionSyntax { Expression: var entry }
                    && (model.GetTypeInfo(entry).Type is INamedTypeSymbol { TypeArguments: var arguments } && arguments.Any(Holds)
                        || entry is InvocationExpressionSyntax { ArgumentList.Arguments: [var row] } && Holds(model.GetTypeInfo(row.Expression).Type));

            return isOfARow ? StateWrite(model.BoundLoosely(assignment.Right)) : null;
        }

        return assignment.Parent is not InitializerExpressionSyntax && IsNavigation(property) ? RowWrite.Change : null;
    }

    /// <summary>The write that gives a row <paramref name="state"/>. A state read at runtime, or a column's value, is a change.</summary>
    private static RowWrite StateWrite(ISymbol? state) => state is IFieldSymbol { ContainingType.Name: "EntityState", Name: var name }
        ? name switch { "Added" => RowWrite.Add, "Deleted" => RowWrite.Remove, "Detached" or "Unchanged" => RowWrite.Release, _ => RowWrite.Change }
        : RowWrite.Change;

    /// <summary>
    /// The members under <paramref name="node"/> that make a write the model cannot bind (<see cref="IsUnbound"/>):
    /// such a one may write one of the entities, so a guard reports it.
    /// </summary>
    public static IEnumerable<string> Unbound(SemanticModel model, SyntaxNode node) => node.DescendantNodes()
        .Where(candidate => IsUnbound(model, candidate))
        .Select(candidate => $"{candidate.SyntaxTree.FilePath}: {EnclosingMember.Of(candidate)}");

    /// <summary>
    /// Whether <paramref name="node"/> is a call spelt as a row write, or an assignment of <c>State</c> or
    /// <c>CurrentValue</c>, that the model cannot bind.
    /// </summary>
    public static bool IsUnbound(SemanticModel model, SyntaxNode node) => node switch
    {
        InvocationExpressionSyntax call => call.CalledName() is { } name
            && (RowMethods.ContainsKey(name) || BulkMethods.ContainsKey(name))
            && model.BoundLoosely(call) is null,
        AssignmentExpressionSyntax { Left: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "State" or "CurrentValue" } target } =>
            model.BoundLoosely(target) is null,
        _ => false,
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
