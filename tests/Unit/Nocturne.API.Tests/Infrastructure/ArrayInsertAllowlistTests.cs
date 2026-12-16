using Microsoft.CodeAnalysis.CSharp;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// <c>ArrayInsertScope</c> moves every insert site that checks it from the change tracker's save to an array insert,
/// which writes no mutation audit row. Only the sample-data seed opens it, and only the sites listed here check it or
/// insert by arrays. A new member of any of them is added here deliberately or not at all.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class ArrayInsertAllowlistTests
{
    private const string Scope = "Nocturne.Infrastructure.Data.Extensions.ArrayInsertScope";

    private const string Extensions = "Nocturne.Infrastructure.Data.Extensions.ArrayInsertExtensions";

    private static CSharpCompilation Compilation => RepoCompilation.Under("src");

    private static readonly AllowlistFence Opens = new(
        "opens ArrayInsertScope",
        new Dictionary<string, string>
        {
            ["src/API/Nocturne.API/Services/Seeding/SampleDataHistoryWriter.cs: SampleDataHistoryWriter.WriteAsync"] =
                "the seed's readings, treatments and device statuses, written by a system-attributed scope",
            ["src/API/Nocturne.API/Services/Seeding/SampleDataHistoryWriter.cs: SampleDataHistoryWriter.WriteActivityAsync"] =
                "the seed's heart rates and step counts, written by a system-attributed scope",
        },
        source => Compilation.Reaching(source, Scope, "Open").Members(source));

    private static readonly Dictionary<string, string> Sites = new()
    {
        ["src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/BulkInsertExtensions.cs: BulkInsertExtensions.InsertUnblockedAsync"] =
            "the V4 records' bulk create, after its blocking filter",
        ["src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/Health/HealthSeriesRepository.cs: HealthSeriesRepository.UpsertAsync"] =
            "the health series' new rows, after the sync-key and id matches",
        ["src/Infrastructure/Nocturne.Infrastructure.Data/Services/Deduplication/DuplicateLinker.cs: DuplicateLinker.LinkChunkAsync"] =
            "the duplicate links of the records a bulk create inserted",
    };

    private static readonly AllowlistFence Inserts = new(
        "inserts by arrays", Sites, source => Compilation.Reaching(source, Extensions, "InsertByArraysAsync").Members(source));

    private static readonly AllowlistFence Checks = new(
        "checks ArrayInsertScope.IsOpen", Sites, source => Compilation.Reaching(source, Scope, "IsOpen").Members(source));

    [Fact]
    public void OnlyTheSeedOpensTheScope()
    {
        Opens.Unlisted(RepoSources.Src).Should().BeEmpty($"only the allowlisted members may be the code that {Opens.Rule}");
        Opens.Stale(RepoSources.Src).Should().BeEmpty("a stale entry would silently cover a future call in that member");
    }

    [Fact]
    public void OnlyTheListedSitesCheckTheScope()
    {
        Checks.Unlisted(RepoSources.Src).Should().BeEmpty($"only the allowlisted members may be the code that {Checks.Rule}");
        Checks.Stale(RepoSources.Src).Should().BeEmpty("a stale entry would silently cover a future check in that member");
    }

    [Fact]
    public void OnlyTheListedSitesInsertByArrays()
    {
        Inserts.Unlisted(RepoSources.Src).Should().BeEmpty($"only the allowlisted members may be the code that {Inserts.Rule}");
        Inserts.Stale(RepoSources.Src).Should().BeEmpty("a stale entry would silently cover a future call in that member");
    }

    [Fact]
    public void NoNameOfTheScopeIsLeftUnbound()
    {
        var unbound = RepoSources.Src.SelectMany(source =>
            new[] { "Open", "IsOpen" }.SelectMany(member => Compilation.Reaching(source, Scope, member).UnboundMembers(source))
                .Concat(Compilation.Reaching(source, Extensions, "InsertByArraysAsync").UnboundMembers(source))).ToList();

        unbound.Should().BeEmpty("a name the scan cannot bind proves nothing about what it reaches");
    }

    [Theory]
    [InlineData("class C { void M() { Nocturne.Infrastructure.Data.Extensions.ArrayInsertScope.Open(); } }", 1)]
    [InlineData("using Scope = Nocturne.Infrastructure.Data.Extensions.ArrayInsertScope;\nclass C { void M() { Scope.Open(); } }", 1)]
    [InlineData("using static Nocturne.Infrastructure.Data.Extensions.ArrayInsertScope;\nclass C { void M() { Open(); } }", 1)]
    [InlineData("using static Nocturne.Infrastructure.Data.Extensions.ArrayInsertScope;\nclass C { bool M() => IsOpen; }", 1)]
    [InlineData("using Nocturne.Infrastructure.Data.Extensions;\nclass C { System.Func<System.IDisposable> M() => ArrayInsertScope.Open; }", 1)]
    [InlineData("using Nocturne.Infrastructure.Data.Extensions;\nclass C { Task M(Nocturne.Infrastructure.Data.NocturneDbContext db) => db.InsertByArraysAsync(new List<object>(), default); }", 1)]
    [InlineData("class C { void M() { Other.Open(); } }\nclass Other { public static void Open() { } }", 0)]
    public void TheGuardSeesTheScopeHoweverItIsSpelt(string source, int expected)
    {
        var compilation = RepoCompilation.OfSnippet(source);
        var tree = RepoCompilation.SnippetTree(compilation);
        var snippet = SourceFile.Of(tree);
        var scans = new[] { compilation.Reaching(snippet, Scope, "Open"), compilation.Reaching(snippet, Scope, "IsOpen"), compilation.Reaching(snippet, Extensions, "InsertByArraysAsync") };

        scans.Sum(scan => scan.Nodes.Count).Should().Be(expected);
        scans.SelectMany(scan => scan.Unbound).Should().BeEmpty();
    }
}
