using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// The connector services and publishers reach the data tables through repository contracts: no file
/// under <see cref="Folders"/> names a context, the context factory, a type of an entity namespace or of
/// the Infrastructure.Data query extensions. This is the per-folder form of #3103 that
/// <see cref="HostPersistenceGuardTests"/>, which guards by concept, cannot express.
/// </summary>
/// <remarks>
/// A name is one when the model binds it to one of <see cref="ForbiddenTypes"/>, or to a namespace or a
/// member of a namespace under <see cref="ForbiddenNamespaces"/>: a <c>using</c> of it, a qualified name,
/// an alias, an extension method called without its type. A spelling of those the model cannot bind is reported.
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

    private static readonly string[] ForbiddenTypes =
    [
        "Nocturne.Infrastructure.Data.NocturneDbContext",
        "Nocturne.Infrastructure.Data.INocturneDbContextFactory",
    ];

    private static readonly string[] ForbiddenNamespaces =
    [
        "Nocturne.Infrastructure.Data.Entities",
        "Nocturne.Infrastructure.Data.Extensions",
    ];

    private static readonly HashSet<string> Spellings =
        [.. ForbiddenTypes.Concat(ForbiddenNamespaces).Select(name => name[(name.LastIndexOf('.') + 1)..])];

    [Fact]
    public void NoConnectorServiceFileNamesTheDataLayer()
    {
        var compilation = RepoCompilation.Under("src");
        var scans = Folders.SelectMany(RepoSources.Under).Select(file => (file.Path, Scan: Scan(compilation, file.Tree))).ToList();

        scans.SelectMany(scan => scan.Scan.Unbound.Select(name => $"{scan.Path}({name})")).Should().BeEmpty(
            "a name the scan cannot bind proves nothing about the data layer it reaches");
        scans.SelectMany(scan => scan.Scan.Named.Select(name => $"{scan.Path}({name})")).Should().BeEmpty(
            "a connector service reaches the data tables through a repository contract");
    }

    [Theory]
    [InlineData("class C { Nocturne.Infrastructure.Data.NocturneDbContext? db; }", "NocturneDbContext")]
    [InlineData("using Db = Nocturne.Infrastructure.Data.NocturneDbContext;\nclass C { Db? db; }", "NocturneDbContext", "Db")]
    [InlineData("using Nocturne.Infrastructure.Data.Entities;\nclass C { }", "Entities")]
    [InlineData("class C { Nocturne.Infrastructure.Data.Entities.AlertRuleEntity? row; }", "Entities", "AlertRuleEntity")]
    [InlineData("using Nocturne.Infrastructure.Data.Extensions;\nclass C { }", "Extensions")]
    [InlineData("using static Nocturne.Infrastructure.Data.Extensions.ArrayInsertScope;\nclass C { void M() { Open(); } }", "Extensions", "ArrayInsertScope", "Open")]
    [InlineData("class C { object? M(INocturneDbContextFactory f) => f; }\ninterface INocturneDbContextFactory { }")]
    [InlineData("class C { Entities? e; }\nclass Entities { }")]
    [InlineData("class C { Db? db; }", "Db")]
    [InlineData("class C { bool M(Microsoft.EntityFrameworkCore.DbUpdateException e) => e.IsUniqueViolation(); }", "IsUniqueViolation")]
    public void TheGuardSeesTheDataLayerHoweverItIsSpelt(string source, params string[] named)
    {
        const string support = "global using Db = Nocturne.Infrastructure.Data.NocturneDbContext;\nglobal using Nocturne.Infrastructure.Data.Extensions;";
        var compilation = RepoCompilation.OfSnippet(source, support);
        var scan = Scan(compilation, RepoCompilation.SnippetTree(compilation));

        scan.Unbound.Should().BeEmpty();
        scan.Named.Distinct().Should().BeEquivalentTo(named);
    }

    [Fact]
    public void TheGuardReportsADataLayerNameItCannotBind()
    {
        var compilation = RepoCompilation.OfSnippet("class C { Missing.NocturneDbContext? db; }");

        Scan(compilation, RepoCompilation.SnippetTree(compilation)).Unbound.Should().NotBeEmpty();
    }

    private static (List<string> Named, List<string> Unbound) Scan(CSharpCompilation compilation, SyntaxTree tree)
    {
        var model = compilation.GetSemanticModel(tree);
        var named = new List<string>();
        var unbound = new List<string>();

        foreach (var name in tree.GetRoot().DescendantNodes().OfType<SimpleNameSyntax>())
        {
            var spelling = name.Identifier.ValueText;
            if (model.BoundLoosely(name) is not { } symbol)
            {
                if (Spellings.Contains(spelling))
                    unbound.Add(spelling);
            }
            else if (IsDataLayer(symbol))
            {
                named.Add(spelling);
            }
        }

        return (named, unbound);
    }

    private static bool IsDataLayer(ISymbol symbol)
    {
        if (symbol is ITypeSymbol type && ForbiddenTypes.Contains(type.OriginalDefinition.ToDisplayString()))
            return true;

        var space = symbol as INamespaceSymbol ?? symbol.ContainingNamespace;
        return space is not null && ForbiddenNamespaces.Any(forbidden =>
            space.ToDisplayString() is var display && (display == forbidden || display.StartsWith(forbidden + ".", StringComparison.Ordinal)));
    }
}
