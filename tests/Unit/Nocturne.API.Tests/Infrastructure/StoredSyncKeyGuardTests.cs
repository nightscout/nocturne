using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// A model is written onto a stored row that carries a data source only inside
/// <c>StoredDataSourceExtensions.EditKeepingSyncKey</c> or <c>UpsertKeepingSyncKey</c>, which hold the rule for
/// the key such a row keeps. A write outside them is listed here with its reason.
/// </summary>
/// <remarks>
/// It sees the mappers' <c>UpdateEntity</c> and the repository methods and delegates that stand for one, by the
/// names in <see cref="Writers"/>. It does not see a write under another name, or an assignment of the columns. A
/// repository method that only forwards to a mapper is judged where it is called.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class StoredSyncKeyGuardTests
{
    private const string Repositories = "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories";

    private static readonly string[] Writers = ["UpdateEntity", "ApplyUpdate", "applyUpdate", "ApplySyncUpsert", "Apply"];

    private static readonly string[] KeepingTheKey = ["EditKeepingSyncKey", "UpsertKeepingSyncKey"];

    private static readonly string[] SourcedRows = ["ISourcedEntity", "StateSpanEntity", "SystemEventEntity"];

    private static readonly string[] Allowed =
    [
        // Each hands its write to HealthSeriesUpsertPlan, which calls it inside the rule.
        $"{Repositories}/ActivityRecordRepository.cs: ActivityRecordRepository.WriteHealthSeriesAsync",
        $"{Repositories}/Health/HealthSeriesRepository.cs: HealthSeriesRepository.UpsertAsync",
        // An upsert matches the row by the sync key the model carries, so the write leaves that key as it was.
        // ReplaceChangedAsync names the row by its old key and moves it onto the model's, which no other row holds.
        $"{Repositories}/V4/SyncUpsertRepositoryBase.cs: SyncUpsertRepositoryBase.WriteSyncUpsert",
    ];

    private static readonly Lazy<MemberUses> Outside = new(() =>
    {
        var compilation = RepoCompilation.Under("src");
        return MemberUses.Of(RepoSources.Under(Repositories)
            .Where(source => Writers.Any(name => source.Text.Contains(name, StringComparison.Ordinal)))
            .Select(source => OutsideTheRule(compilation, source.Tree)));
    });

    [Fact]
    public void OnlyTheAllowlistWritesAStoredRowOutsideTheRule()
    {
        Outside.Value.Unbound.Should().BeEmpty("a name the scan cannot bind may be such a write");
        Outside.Value.Members.Except(Allowed).Should().BeEmpty(
            "a write to a stored row keeps its sync key: call it inside EditKeepingSyncKey or UpsertKeepingSyncKey");
    }

    [Fact]
    public void EveryAllowlistEntryStillWritesOutsideTheRule()
    {
        Allowed.Except(Outside.Value.Members).Should().BeEmpty("a stale entry would silently cover a future write in that member");
    }

    [Theory]
    [InlineData("class C { void M(Row row) => Mapper.UpdateEntity(row, 1); }", true)]
    [InlineData("class C { void M(Row row) => row.Other(() => Mapper.UpdateEntity(row, 1)); }", true)]
    [InlineData("class C<T> where T : Row { void M(T row, Action<T, int> applyUpdate) => applyUpdate(row, 1); }", true)]
    [InlineData("class C { void M(Row row) => row.UpsertKeepingSyncKey(() => Mapper.UpdateEntity(row, 1)); }", false)]
    [InlineData("class C { void M(Row row) => row.EditKeepingSyncKey(() => { Mapper.UpdateEntity(row, 1); }); }", false)]
    [InlineData("class C { void ApplyUpdate(Row row, int model) => Mapper.UpdateEntity(row, model); }", false)]
    [InlineData("class C { void M(Unsourced row) => Mapper.UpdateEntity(row, 1); }", false)]
    public void TheScanSeesAWriteOutsideTheRule(string source, bool seen)
    {
        var snippet = RepoCompilation.OfSnippet(source, Support);

        var uses = OutsideTheRule(snippet, RepoCompilation.SnippetTree(snippet));

        uses.Unbound.Should().BeEmpty();
        uses.Members.Should().HaveCount(seen ? 1 : 0);
    }

    private const string Support = """
        interface ISourcedEntity { }
        class Row : ISourcedEntity { }
        class Unsourced { }
        static class Mapper
        {
            public static void UpdateEntity(Row row, int model) { }
            public static void UpdateEntity(Unsourced row, int model) { }
        }
        static class Rule
        {
            public static void EditKeepingSyncKey(this Row row, Action edit) { }
            public static void UpsertKeepingSyncKey(this Row row, Action edit) { }
            public static void Other(this Row row, Action edit) { }
        }
        """;

    private static MemberUses OutsideTheRule(CSharpCompilation compilation, SyntaxTree tree)
    {
        var model = compilation.GetSemanticModel(tree);
        var uses = new MemberUses([], []);
        foreach (var name in tree.GetRoot().DescendantNodes().OfType<SimpleNameSyntax>()
            .Where(name => Writers.Contains(name.Identifier.ValueText)))
        {
            if (model.BoundLoosely(name) is not { } symbol)
                uses.Unbound.Add($"{tree.FilePath}:{name.GetLocation().GetLineSpan().StartLinePosition.Line + 1}: {name}");
            else if (WritesASourcedRow(symbol) && !InsideTheRule(name) && !InAForwarder(model, name))
                uses.Members.Add($"{tree.FilePath}: {EnclosingMember.Of(name)}");
        }

        return uses.Distinct();
    }

    private static bool WritesASourcedRow(ISymbol symbol) => symbol switch
    {
        IMethodSymbol { Parameters: [{ Type: var row }, ..] } => IsSourced(row),
        IParameterSymbol { Type: INamedTypeSymbol { DelegateInvokeMethod.Parameters: [{ Type: var row }, ..] } } => IsSourced(row),
        _ => false,
    };

    private static bool IsSourced(ITypeSymbol row) =>
        row is ITypeParameterSymbol parameter
            ? parameter.ConstraintTypes.Any(IsSourced)
            : row.AllInterfaces.Append(row).Any(type => SourcedRows.Contains(type.Name));

    private static bool InsideTheRule(SyntaxNode node) =>
        node.Ancestors().OfType<LambdaExpressionSyntax>().Any(lambda =>
            lambda.Parent is ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax call } }
            && KeepingTheKey.Contains(call.Name.Identifier.ValueText));

    private static bool InAForwarder(SemanticModel model, SyntaxNode node) =>
        node.FirstAncestorOrSelf<MethodDeclarationSyntax>() is { } method
        && Writers.Contains(method.Identifier.ValueText)
        && model.GetDeclaredSymbol(method) is { } declared
        && WritesASourcedRow(declared);
}
