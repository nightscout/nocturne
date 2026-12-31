using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// <c>ArrayInsertScope</c> moves every insert site that checks it from the change tracker's save to an array insert,
/// which writes no mutation audit row. Only the sample-data seed opens it, and only the sites listed here check it or
/// insert by arrays. A new member of any of them is added here deliberately or not at all.
/// </summary>
/// <remarks>
/// A member opens, checks or inserts when a name in it binds to <c>ArrayInsertScope.Open</c>,
/// <c>ArrayInsertScope.IsOpen</c> or <c>ArrayInsertExtensions.InsertByArraysAsync</c>, however the type is spelt.
/// The scope's members are bound only in the files that spell <c>ArrayInsertScope</c> or a <c>global using</c> alias of it.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class ArrayInsertAllowlistTests
{
    private const string Scope = "Nocturne.Infrastructure.Data.Extensions.ArrayInsertScope";

    private const string Extensions = "Nocturne.Infrastructure.Data.Extensions.ArrayInsertExtensions";

    private static readonly Dictionary<string, string> Opens = new()
    {
        ["src/API/Nocturne.API/Services/Seeding/SampleDataHistoryWriter.cs: SampleDataHistoryWriter.WriteAsync"] =
            "the seed's readings, treatments and device statuses, written by a system-attributed scope",
        ["src/API/Nocturne.API/Services/Seeding/SampleDataHistoryWriter.cs: SampleDataHistoryWriter.WriteActivityAsync"] =
            "the seed's heart rates and step counts, written by a system-attributed scope",
    };

    private static readonly Dictionary<string, string> Sites = new()
    {
        ["src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/BulkInsertExtensions.cs: BulkInsertExtensions.InsertUnblockedAsync"] =
            "the V4 records' bulk create, after its blocking filter",
        ["src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/Health/HealthSeriesRepository.cs: HealthSeriesRepository.UpsertOnceAsync"] =
            "the health series' new rows, after the sync-key and id matches",
        ["src/Infrastructure/Nocturne.Infrastructure.Data/Services/Deduplication/DuplicateLinker.cs: DuplicateLinker.LinkChunkAsync"] =
            "the duplicate links of the records a bulk create inserted",
    };

    public static TheoryData<string> Fences() => ["Open", "IsOpen", "InsertByArraysAsync"];

    [Theory]
    [MemberData(nameof(Fences))]
    public void Only_the_listed_members_use_it(string member)
    {
        var uses = ScanSrc(member);

        uses.Unbound.Should().BeEmpty($"a {member} the scan cannot bind may be the array insert's");
        uses.Members.Except(AllowedFor(member).Keys).Should().BeEmpty(
            $"only the allowlisted members may use {member}: the seed opens the scope, and the listed sites check it and insert by arrays");
    }

    [Theory]
    [MemberData(nameof(Fences))]
    public void Every_listed_member_still_uses_it(string member) =>
        AllowedFor(member).Keys.Except(ScanSrc(member).Members).Should().BeEmpty("a stale entry would silently cover a future use in that member");

    [Theory]
    [InlineData("using S = Nocturne.Infrastructure.Data.Extensions.ArrayInsertScope;\nclass C { IDisposable M() => S.Open(); }", "Open")]
    [InlineData("using static Nocturne.Infrastructure.Data.Extensions.ArrayInsertScope;\nclass C { IDisposable M() => Open(); }", "Open")]
    [InlineData("class C { bool M() => global::Nocturne.Infrastructure.Data.Extensions.ArrayInsertScope.IsOpen; }", "IsOpen")]
    [InlineData("using static Nocturne.Infrastructure.Data.Extensions.ArrayInsertScope;\nclass C { bool M() => IsOpen; }", "IsOpen")]
    [InlineData("using A = Nocturne.Infrastructure.Data.Extensions.ArrayInsertExtensions;\nclass Row { }\nclass C { Task M(Nocturne.Infrastructure.Data.NocturneDbContext db, List<Row> rows) => A.InsertByArraysAsync<Row>(db, rows, default); }", "InsertByArraysAsync")]
    public void The_guard_sees_a_use_however_the_type_is_spelt(string source, string member)
    {
        var compilation = RepoCompilation.OfSnippet(source);
        var uses = Scan(compilation, RepoCompilation.SnippetTree(compilation), member);

        uses.Unbound.Should().BeEmpty();
        uses.Members.Should().Equal(": C.M");
    }

    [Fact]
    public void A_global_alias_puts_a_file_in_the_scan()
    {
        var compilation = RepoCompilation.OfSnippet(
            "class C { bool M() => Arrays.IsOpen; }",
            "global using Arrays = Nocturne.Infrastructure.Data.Extensions.ArrayInsertScope;");

        Spellings(compilation).Should().Contain("Arrays");
        Scan(compilation, RepoCompilation.SnippetTree(compilation), "IsOpen").Members.Should().Equal(": C.M");
    }

    [Fact]
    public void An_open_of_another_type_is_not_an_open()
    {
        var compilation = RepoCompilation.OfSnippet("class C { void M(System.IO.FileInfo f) { f.Open(System.IO.FileMode.Open).Dispose(); } }");
        var uses = Scan(compilation, RepoCompilation.SnippetTree(compilation), "Open");

        uses.Unbound.Should().BeEmpty();
        uses.Members.Should().BeEmpty();
    }

    private static Dictionary<string, string> AllowedFor(string member) => member == "Open" ? Opens : Sites;

    private static MemberUses ScanSrc(string member)
    {
        var compilation = RepoCompilation.Under("src");
        var spellings = Spellings(compilation);

        return MemberUses.Of(RepoSources.Src
            .Where(source => member == "InsertByArraysAsync" || spellings.Any(spelling => source.Text.Contains(spelling, StringComparison.Ordinal)))
            .Select(source => compilation.MembersUsing(source, [member], symbol => Matches(symbol, member))));
    }

    private static MemberUses Scan(CSharpCompilation compilation, SyntaxTree tree, string member) =>
        compilation.MembersUsing(tree, [member], symbol => Matches(symbol, member));

    private static bool Matches(ISymbol symbol, string member) =>
        member == "InsertByArraysAsync" ? symbol.IsMember(Extensions, member) : symbol.IsMember(Scope, member);

    private static IEnumerable<string> Spellings(CSharpCompilation compilation) =>
        compilation.GlobalAliases(symbol => symbol.ToDisplayString() == Scope).Prepend("ArrayInsertScope");
}
