using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// <c>sensor_glucose.is_secondary_stream</c> holds the outcome of the stream rule over each bucket's
/// visible readings, and <c>GlucoseStreamFlags</c> recomputes it whole buckets at a time under the
/// tenant's stream lock. Any other write could set one reading's flag without the rest of its bucket,
/// so only that module's statement may write it.
/// </summary>
/// <remarks>
/// A write is any assignment of the <c>SensorGlucoseEntity.IsSecondaryStream</c> property, however it
/// is reached (initializer, compound, null-conditional, deconstruction, <c>ref</c> or <c>out</c>), an
/// <c>ExecuteUpdate</c> setter selecting it, or SQL setting <c>is_secondary_stream</c>. Migrations are
/// exempt: they add the column and leave the values to the recompute job.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public partial class SecondaryStreamWriterGuardTests
{
    private const string Entity = "Nocturne.Infrastructure.Data.Entities.V4.SensorGlucoseEntity";
    private const string Flag = "IsSecondaryStream";

    private const string Usings = "using Microsoft.EntityFrameworkCore; using Nocturne.Infrastructure.Data.Entities.V4;\n";

    private static readonly string[] Writers =
    [
        "src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/GlucoseStreamFlags.cs: GlucoseStreamFlags.WriteAsync",
    ];

    private static readonly Lazy<(List<string> Found, List<string> Unbound)> Scan = new(() =>
    {
        var compilation = RepoCompilation.Under("src");
        var found = new List<string>();
        var unbound = new List<string>();

        foreach (var file in RepoSources.Src
                     .Where(s => !s.Path.StartsWith("src/Infrastructure/Nocturne.Infrastructure.Data.Migrations/", StringComparison.Ordinal))
                     .Where(s => s.Text.Contains(Flag, StringComparison.Ordinal) || s.Text.Contains("is_secondary_stream", StringComparison.Ordinal)))
        {
            var scan = Writes(compilation, file.Tree);
            found.AddRange(scan.Writes.Select(node => $"{file.Path}: {EnclosingMember.Of(node)}"));
            unbound.AddRange(scan.Unbound.Select(node => $"{file.Path}: {EnclosingMember.Of(node)}"));
        }

        return (found.Distinct().ToList(), unbound);
    });

    [Fact]
    public void OnlyTheStreamModuleWritesTheFlag()
    {
        Scan.Value.Unbound.Should().BeEmpty("a flag name the scan cannot bind proves nothing about what it writes");
        Scan.Value.Found.Except(Writers).Should().BeEmpty(
            "a stream flag written outside GlucoseStreamFlags can leave a bucket showing two streams or none");
    }

    [Fact]
    public void TheListedWriterStillWrites()
    {
        Writers.Except(Scan.Value.Found).Should().BeEmpty("a stale entry would cover a future writer in that member");
    }

    [Theory]
    [InlineData("class C { void M(SensorGlucoseEntity g) => g.IsSecondaryStream = true; }", true)]
    [InlineData("class C { object M() => new SensorGlucoseEntity { IsSecondaryStream = true }; }", true)]
    [InlineData("class C { SensorGlucoseEntity M() => new() { IsSecondaryStream = true }; }", true)]
    [InlineData("class C { void M(SensorGlucoseEntity g) => g.IsSecondaryStream |= true; }", true)]
    [InlineData("class C { void M(SensorGlucoseEntity? g) => g?.IsSecondaryStream = true; }", true)]
    [InlineData("class C { void M(SensorGlucoseEntity g, int n) => (g.IsSecondaryStream, n) = (true, 1); }", true)]
    [InlineData("class C { void M(SensorGlucoseEntity g, ref bool flag) { } void N(SensorGlucoseEntity g) => M(g, ref g.IsSecondaryStream); }", true)]
    [InlineData("class C { Task M(IQueryable<SensorGlucoseEntity> q) => q.ExecuteUpdateAsync(s => s.SetProperty(e => e.IsSecondaryStream, true)); }", true)]
    [InlineData("class C { Task M(IQueryable<SensorGlucoseEntity> q) => q.ExecuteUpdateAsync(s => s.SetProperty(e => (e.IsSecondaryStream), true)); }", true)]
    [InlineData("class C { string Sql => \"UPDATE sensor_glucose SET mgdl = 1, is_secondary_stream = true\"; }", true)]
    [InlineData("class C { object M(IQueryable<SensorGlucoseEntity> q) => q.Where(e => !e.IsSecondaryStream); }", false)]
    [InlineData("class C { bool M(SensorGlucoseEntity g) => g.IsSecondaryStream; }", false)]
    [InlineData("class C { string Sql => \"SELECT id FROM sensor_glucose WHERE NOT is_secondary_stream\"; }", false)]
    [InlineData("class C { void M(SensorGlucoseEntity g) => g.IsDuplicate = true; }", false)]
    [InlineData("class Other { public bool IsSecondaryStream; } class C { void M(Other o) => o.IsSecondaryStream = true; }", false)]
    public void RecognisesAWrite(string source, bool write)
    {
        var compilation = RepoCompilation.OfSnippet(Usings + source);
        var scan = Writes(compilation, RepoCompilation.SnippetTree(compilation));

        scan.Unbound.Should().BeEmpty();
        scan.Writes.Any().Should().Be(write);
    }

    [Fact]
    public void TheGuardReportsAFlagNameItCannotBind()
    {
        var compilation = RepoCompilation.OfSnippet("class C { void M(Missing g) => g.IsSecondaryStream = true; }");

        Writes(compilation, RepoCompilation.SnippetTree(compilation)).Unbound.Should().NotBeEmpty();
    }

    private static (List<SyntaxNode> Writes, List<SyntaxNode> Unbound) Writes(CSharpCompilation compilation, SyntaxTree tree)
    {
        var model = compilation.GetSemanticModel(tree);
        var writes = new List<SyntaxNode>();
        var unbound = new List<SyntaxNode>();

        foreach (var name in tree.GetRoot().DescendantNodes().OfType<SimpleNameSyntax>().Where(name => name.Identifier.ValueText == Flag))
        {
            if (model.BoundLoosely(name) is not { } symbol)
                unbound.Add(name);
            else if (symbol.IsMember(Entity, Flag) && (name.Operand().IsWritten() || name.Operand().IsSetPropertySelector(model)))
                writes.Add(name);
        }

        foreach (var (node, sql) in SqlLiterals.In(tree))
        {
            if (FlagWrite().IsMatch(sql))
                writes.Add(node);
        }

        return (writes, unbound);
    }

    [GeneratedRegex(@"\bset\b[^;]*\bis_secondary_stream\s*=", RegexOptions.IgnoreCase)]
    private static partial Regex FlagWrite();
}
