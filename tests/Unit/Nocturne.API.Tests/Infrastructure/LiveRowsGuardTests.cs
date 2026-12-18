using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// Raw SQL over a soft-deletable table takes its tenant and <c>deleted_at IS NULL</c> predicates from
/// <see cref="Nocturne.Infrastructure.Data.Extensions.LiveRows"/>, since a hand-written copy can lose
/// the soft-delete predicate with no warning. Index definitions in migrations, entity configurations
/// and <c>ModelConventions</c> are not reads and are not scanned.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public partial class LiveRowsGuardTests
{
    private static readonly string[] NotReads =
    [
        "src/Infrastructure/Nocturne.Infrastructure.Data.Migrations/",
        "src/Infrastructure/Nocturne.Infrastructure.Data/EntityConfigurations/",
        "src/Infrastructure/Nocturne.Infrastructure.Data/ModelConventions.cs",
    ];

    /// <summary>Members that write the predicate by hand, each with why it is not a live read.</summary>
    private static readonly Dictionary<string, string> Allowed = new()
    {
        ["src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/LiveRows.cs: LiveRows.Expand"] =
            "the fragment itself, which every other read takes its predicate from",
    };

    [Fact]
    public void NoRawSqlWritesTheSoftDeletePredicateByHand()
    {
        var found = Writers(RepoSources.Src.Where(s => !NotReads.Any(n => s.Path.StartsWith(n, StringComparison.Ordinal)))
            .Select(s => (s.Path, s.Tree))).ToList();

        found.Except(Allowed.Keys).Should().BeEmpty("a raw read names LIVE_ROWS(alias) and goes through LiveRows");
        Allowed.Keys.Except(found).Should().BeEmpty("a stale entry would cover a future hand-written predicate in that member");
    }

    [Fact]
    public void CatchesAHandWrittenPredicate()
    {
        var tree = CSharpSyntaxTree.ParseText(""""
            class C
            {
                object Read(Guid tenant) => db.FromSql($"""
                    SELECT * FROM boluses WHERE tenant_id = {tenant} AND deleted_at IS NULL
                    """);
                object Quoted() => db.FromSql("SELECT 1 FROM boluses WHERE \"deleted_at\"   is   null");
                object Fine(Guid tenant) => db.FromSql(LiveRows.Apply(tenant, $"SELECT * FROM boluses b WHERE LIVE_ROWS(b)", "b"));
                object Other() => db.FromSql("SELECT 1 FROM boluses WHERE deleted_at IS NOT NULL");
            }
            """");

        Writers([("src/X.cs", tree)]).Should().Equal("src/X.cs: C.Read", "src/X.cs: C.Quoted");
    }

    private static IEnumerable<string> Writers(IEnumerable<(string Path, SyntaxTree Tree)> sources) =>
        sources
            .SelectMany(s => SqlLiterals.In(s.Tree)
                .Where(l => SoftDeletePredicate().IsMatch(l.Text))
                .Select(l => $"{s.Path}: {EnclosingMember.Of(l.Node)}"))
            .Distinct();

    [GeneratedRegex(@"""?\bdeleted_at""?\s+IS\s+NULL\b", RegexOptions.IgnoreCase)]
    private static partial Regex SoftDeletePredicate();
}
