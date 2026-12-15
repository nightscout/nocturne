using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Nocturne.Infrastructure.Data.Repositories.V4;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// <see cref="DecomposedTreatmentTables"/> runs audited soft deletes over the treatment tables on a
/// context its caller opened. It is public for the treatment decomposer's delete paths alone, so no
/// other file of the host names it in code, under whatever alias or using it is spelt.
/// </summary>
/// <remarks>
/// The scan binds every name in a file that mentions the type, and fails on a mention it cannot bind. A file that
/// reaches the type through an alias or <c>global using</c> declared in a file that does not mention it is not seen.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class DecomposedTreatmentTablesGuardTests
{
    private const string Allowed = "src/API/Nocturne.API/Services/V4/TreatmentDecomposer.cs";

    private const string TypeName = nameof(DecomposedTreatmentTables);

    private const string FullName = "Nocturne.Infrastructure.Data.Repositories.V4." + TypeName;

    [Fact]
    public void OnlyTheTreatmentDecomposerNamesTheTablesInTheHost()
    {
        var scans = RepoSources.Under("src/API")
            .Where(source => source.Path != Allowed && source.Text.Contains(TypeName, StringComparison.Ordinal))
            .Select(source => (source.Path, Scan: Names(RepoCompilation.Api, source.Tree)))
            .ToList();

        scans.SelectMany(scan => scan.Scan.Unbound.Select(name => $"{scan.Path}: {name}")).Should().BeEmpty("a mention the scan cannot bind proves nothing");
        scans.Where(scan => scan.Scan.Names).Select(scan => scan.Path)
            .Should().BeEmpty("the treatment tables are reached through the treatment module's service");
    }

    [Fact]
    public void TheTreatmentDecomposerStillNamesThem() =>
        Names(RepoCompilation.Api, RepoSources.Under("src/API").Single(source => source.Path == Allowed).Tree).Names
            .Should().BeTrue("the allowance outlives the use it excuses");

    [Theory]
    [InlineData("using Nocturne.Infrastructure.Data.Repositories.V4;\nclass C { void M() => DecomposedTreatmentTables.All.Count(); }", true)]
    [InlineData("using T = Nocturne.Infrastructure.Data.Repositories.V4.DecomposedTreatmentTables; class C { }", true)]
    [InlineData("using T = Nocturne.Infrastructure.Data.Repositories.V4.DecomposedTreatmentTables; class C { void M() => T.All.Count(); }", true)]
    [InlineData("using static Nocturne.Infrastructure.Data.Repositories.V4.DecomposedTreatmentTables; class C { void M() => All.Count(); }", true)]
    [InlineData("class C { void M() => global::Nocturne.Infrastructure.Data.Repositories.V4.DecomposedTreatmentTables.All.Count(); }", true)]
    [InlineData("class C { void M() => typeof(Nocturne.Infrastructure.Data.Repositories.V4.DecomposedTreatmentTables); }", true)]
    [InlineData("/// <see cref=\"DecomposedTreatmentTables\"/>\nclass C { string S = \"DecomposedTreatmentTables\"; }", false)]
    [InlineData("class DecomposedTreatmentTables { public static int All; }\nclass C { void M() => DecomposedTreatmentTables.All.ToString(); }", false)]
    public void FindsANameInCodeOnly(string source, bool expected)
    {
        var compilation = RepoCompilation.OfSnippet(source);
        var scan = Names(compilation, RepoCompilation.SnippetTree(compilation));

        scan.Unbound.Should().BeEmpty();
        scan.Names.Should().Be(expected);
    }

    [Fact]
    public void ReportsANameItCannotBind()
    {
        var compilation = RepoCompilation.OfSnippet("class C { void M() => Missing.DecomposedTreatmentTables.All.ToString(); }");

        Names(compilation, RepoCompilation.SnippetTree(compilation)).Unbound.Should().NotBeEmpty();
    }

    private static (bool Names, List<string> Unbound) Names(CSharpCompilation compilation, SyntaxTree tree)
    {
        var model = compilation.GetSemanticModel(tree);
        var names = false;
        var unbound = new List<string>();

        foreach (var name in tree.GetRoot().DescendantNodes().OfType<SimpleNameSyntax>())
        {
            var symbol = model.Bound(name);
            if (symbol is null && name.Identifier.ValueText == TypeName)
                unbound.Add($"{tree.GetLineSpan(name.Span).StartLinePosition.Line + 1}: {name.Parent}");
            else if ((symbol is IAliasSymbol alias ? alias.Target : symbol) is INamedTypeSymbol type && type.ToDisplayString() == FullName)
                names = true;
        }

        return (names, unbound);
    }
}
