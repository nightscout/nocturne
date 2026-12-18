using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// The connector services and publishers reach the data tables through repository contracts: no file
/// under <see cref="Folders"/> reaches a context, the context factory, an entity or the
/// Infrastructure.Data query extensions. This is the per-folder form of #3103 that
/// <see cref="HostPersistenceGuardTests"/>, which guards by concept, cannot express.
/// </summary>
/// <remarks>
/// A scan of the bound sources: a file reaches the data layer when a name in it binds to one of those
/// types, namespaces or extension methods, or an expression in it has one of those types, however
/// it is spelt (an alias, a fully qualified name, a <c>var</c> holding what a contract returned).
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class ConnectorServicesPersistenceGuardTests
{
    private static readonly string[] Folders =
    [
        "src/API/Nocturne.API/Services/Connectors",
        "src/API/Nocturne.API/Services/ConnectorPublishing",
    ];

    private static readonly HashSet<string> ForbiddenTypes =
    [
        "Nocturne.Infrastructure.Data.NocturneDbContext",
        "Nocturne.Infrastructure.Data.Services.INocturneDbContextFactory",
    ];

    private static readonly string[] ForbiddenNamespaces =
    [
        "Nocturne.Infrastructure.Data.Entities",
        "Nocturne.Infrastructure.Data.Extensions",
    ];

    [Fact]
    public void NoConnectorServiceFileNamesTheDataLayer()
    {
        var compilation = RepoCompilation.Under("src");
        var trees = Folders.SelectMany(RepoSources.Under).Select(file => file.Tree).ToList();

        trees.SelectMany(tree => compilation.Unresolved(tree)).Should().BeEmpty("a reference the scan cannot bind may be the data layer's");
        trees.SelectMany(tree => Reaches(compilation, tree)).Should().BeEmpty("a connector service reaches the data tables through a repository contract");
    }

    [Theory]
    [InlineData("using Db = Nocturne.Infrastructure.Data.NocturneDbContext;\nclass C { void M(Db db) { } }")]
    [InlineData("class C { void M(Nocturne.Infrastructure.Data.Services.INocturneDbContextFactory f) { } }")]
    [InlineData("using Nocturne.Infrastructure.Data.Entities;\nclass C { }")]
    [InlineData("class C { object M(Repo r) { var db = r.Context(); return db; } }")]
    [InlineData("using static Nocturne.Infrastructure.Data.Entities.AlertCustomSoundEntity;\nclass C { }")]
    public void The_guard_sees_the_data_layer_however_it_is_spelt(string source)
    {
        var compilation = RepoCompilation.OfSnippet(source, Support);
        var tree = RepoCompilation.SnippetTree(compilation);

        compilation.Unresolved(tree).Should().BeEmpty();
        Reaches(compilation, tree).Should().NotBeEmpty();
    }

    [Fact]
    public void A_file_that_names_only_contracts_is_clean()
    {
        var compilation = RepoCompilation.OfSnippet("class C { string M(Repo r) => r.Name(); }", Support);

        Reaches(compilation, RepoCompilation.SnippetTree(compilation)).Should().BeEmpty();
    }

    [Fact]
    public void A_name_the_scan_cannot_bind_is_reported()
    {
        var compilation = RepoCompilation.OfSnippet("class C { void M(MissingContext db) { } }");

        compilation.Unresolved(RepoCompilation.SnippetTree(compilation)).Should().NotBeEmpty();
    }

    private const string Support =
        "class Repo { public Nocturne.Infrastructure.Data.NocturneDbContext Context() => null!; public string Name() => \"\"; }";

    private static List<string> Reaches(CSharpCompilation compilation, SyntaxTree tree)
    {
        var model = compilation.GetSemanticModel(tree);

        return [.. tree.GetRoot().DescendantNodes()
            .OfType<ExpressionSyntax>()
            .Where(expression => IsForbidden(model.Bound(expression)) || IsForbidden(model.GetTypeInfo(expression).Type))
            .Select(expression => $"{tree.FilePath}:{expression.GetLocation().GetLineSpan().StartLinePosition.Line + 1}")
            .Distinct()];
    }

    private static bool IsForbidden(ISymbol? symbol) => symbol switch
    {
        null => false,
        INamespaceSymbol space => InForbiddenNamespace(space),
        IArrayTypeSymbol array => IsForbidden(array.ElementType),
        INamedTypeSymbol type => ForbiddenTypes.Contains(type.OriginalDefinition.ToDisplayString())
                                 || InForbiddenNamespace(type.ContainingNamespace)
                                 || type.TypeArguments.Any(IsForbidden),
        IMethodSymbol method => IsForbidden((method.ReducedFrom ?? method).ContainingType),
        _ => false,
    };

    private static bool InForbiddenNamespace(INamespaceSymbol? space) =>
        space?.ToDisplayString() is { } name
        && ForbiddenNamespaces.Any(forbidden => name == forbidden || name.StartsWith(forbidden + ".", StringComparison.Ordinal));
}
