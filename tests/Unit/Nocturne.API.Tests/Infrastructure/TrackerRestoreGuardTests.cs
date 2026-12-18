using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Nocturne.Core.Models;

namespace Nocturne.API.Tests.Infrastructure;

[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class TrackerRestoreGuardTests
{
    private const string Mapper = "src/Infrastructure/Nocturne.Infrastructure.Data/Mappers/TrackerMapper.cs";
    private const string Declaration = "src/Core/Nocturne.Core.Models/Trackers/TrackerDefinition.cs";

    /// <summary>
    /// Stored rows are restored unchecked, so only the mapper may restore one: any other caller
    /// could build a definition that breaks the rules <see cref="TrackerDefinition.Create"/> holds.
    /// </summary>
    [Fact]
    public void OnlyTheMapperRestoresATrackerDefinition()
    {
        var compilation = RepoCompilation.Under("src");
        var scans = RepoSources.Src
            .Where(file => file.Path != Mapper && file.Path != Declaration)
            .Where(file => file.Text.Contains("Restore", StringComparison.Ordinal))
            .Select(file => (file.Path, Scan: Restores(compilation, file.Tree)))
            .ToList();
        var callers = scans.Where(scan => scan.Scan.Calls > 0).Select(scan => scan.Path).ToList();

        scans.SelectMany(scan => scan.Scan.Unbound).Should().BeEmpty("a Restore the scan cannot bind may be the tracker's");
        callers.Should().BeEmpty("a stored definition is restored unchecked, and only the mapper may do it");
    }

    [Fact]
    public void TheMapperStillRestoresDefinitions()
    {
        var scan = Restores(RepoCompilation.Under("src"), RepoSources.Src.Single(file => file.Path == Mapper).Tree);

        scan.Unbound.Should().BeEmpty("a Restore the scan cannot bind may be the tracker's");
        scan.Calls.Should().BePositive("the scan has to see the restore it allows, or it has stopped seeing restores");
    }

    [Theory]
    [InlineData("class C { object M() { var f = Nocturne.Core.Models.TrackerDefinition.Restore; return f; } }", 1)]
    [InlineData("using TD = Nocturne.Core.Models.TrackerDefinition;\nclass C { object M() { var f = TD.Restore; return f; } }", 1)]
    [InlineData("using static Nocturne.Core.Models.TrackerDefinition;\nclass C { object M() { var f = Restore; return f; } }", 1)]
    [InlineData("class C { object M() { var f = Other.Restore(); return f; } }\nclass Other { public static int Restore() => 0; }", 0)]
    public void The_guard_sees_a_restore_however_the_type_is_spelt(string source, int expected)
    {
        var compilation = RepoCompilation.OfSnippet(source);
        var scan = Restores(compilation, RepoCompilation.SnippetTree(compilation));

        scan.Unbound.Should().BeEmpty();
        scan.Calls.Should().Be(expected);
    }

    private static (int Calls, List<string> Unbound) Restores(CSharpCompilation compilation, SyntaxTree tree)
    {
        var model = compilation.GetSemanticModel(tree);
        var calls = 0;
        var unbound = new List<string>();

        foreach (var name in tree.GetRoot().DescendantNodes().OfType<IdentifierNameSyntax>().Where(name => name.Identifier.ValueText == "Restore"))
        {
            if (model.Bound(name) is not { } symbol)
                unbound.Add($"{tree.FilePath}:{name.GetLocation().GetLineSpan().StartLinePosition.Line + 1}");
            else if (symbol.IsMember("Nocturne.Core.Models.TrackerDefinition", "Restore"))
                calls++;
        }

        return (calls, unbound);
    }
}
