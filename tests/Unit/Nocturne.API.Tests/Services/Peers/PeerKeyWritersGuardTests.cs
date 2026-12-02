using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Nocturne.API.Tests.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Peers;

/// <summary>
/// A refresh or a reinstatement checks signatures against a peer's keys as it read them before it
/// took any lock, and applies the result only if the revision of the peer's row is unchanged. The
/// revision is the row's, so it vouches for the keys only while whatever writes <c>peer_keys</c>
/// writes the peer's row in the same transaction. This names every member that writes the table;
/// <c>EveryPathThatChangesAPeersKeysChangesTheRevisionOfItsRow</c> runs each path that reaches one.
/// </summary>
[Trait("Category", "Unit")]
public partial class PeerKeyWritersGuardTests
{
    private static readonly string[] Writers =
    [
        "src/API/Nocturne.API/Services/Peers/PeerDirectory.cs: PeerDirectory.PinKeyAsync",
        "src/API/Nocturne.API/Services/Peers/PeerDirectory.cs: PeerDirectory.ReinstateAsync",
        "src/API/Nocturne.API/Services/Peers/PeerDirectory.cs: PeerDirectory.RetireKeysNotInAsync",
    ];

    [Fact]
    public void OnlyTheMembersNamedWriteAPeersKeys()
    {
        var writers = RepoSources.Src
            .Where(s => !s.Path.StartsWith("src/Infrastructure/Nocturne.Infrastructure.Data.Migrations/", StringComparison.Ordinal))
            .SelectMany(s => WritesIn(s.Tree).Select(node => $"{s.Path}: {EnclosingMember.Of(node)}"))
            .Distinct()
            .ToList();

        writers.Except(Writers).Should().BeEmpty(
            "a write to a peer's keys that leaves the peer's row alone is not seen by a refresh or a reinstatement " +
            "decided before it; write the row in the same transaction, run the path in " +
            "EveryPathThatChangesAPeersKeysChangesTheRevisionOfItsRow, then name the member here");
        Writers.Except(writers).Should().BeEmpty("a stale entry would cover a future writer in that member");
    }

    [Theory]
    [InlineData("class C { Task M(DbContext db) => db.Database.ExecuteSqlInterpolatedAsync($\"INSERT INTO peer_keys (id) VALUES ({id})\"); }", true)]
    [InlineData("class C { Task M(DbContext db) => db.Database.ExecuteSqlRawAsync(\"delete from peer_keys where peer_id = @p\"); }", true)]
    [InlineData("class C { Task M(DbContext db) => db.Database.ExecuteSqlRawAsync(\"UPDATE  peer_keys SET retired_at = now()\"); }", true)]
    [InlineData("class C { Task M(Db db) => db.PeerKeys.Where(k => k.PeerId == id).ExecuteDeleteAsync(ct); }", true)]
    [InlineData("class C { Task M(Db db) => db.PeerKeys.Where(k => k.PeerId == id).ExecuteUpdateAsync(s => s.SetProperty(k => k.RetiredAt, now), ct); }", true)]
    [InlineData("class C { void M(Db db) { db.PeerKeys.Add(key); } }", true)]
    [InlineData("class C { void M(Db db) { db.Set<PeerKeyEntity>().Remove(key); } }", true)]
    [InlineData("class C { void M(PeerEntity peer) { peer.Keys.Add(new PeerKeyEntity { KeyId = id }); } }", true)]
    [InlineData("class C { Task M(Db db) => db.PeerKeys.AsNoTracking().Where(k => k.PeerId == id).ToListAsync(ct); }", false)]
    [InlineData("class C { Task M(DbContext db) => db.Database.SqlQuery<int>($\"SELECT count(*) FROM peer_keys\").SingleAsync(); }", false)]
    [InlineData("class C { Task M(Db db) => db.PeerKeyBlocks.Where(b => b.Id == id).ExecuteDeleteAsync(ct); }", false)]
    [InlineData("class C { Task M(Db db) => db.Peers.Where(p => p.Id == id).ExecuteUpdateAsync(s => s.SetProperty(p => p.SysUpdatedAt, now), ct); }", false)]
    public void DetectsAWriteToAPeersKeys(string source, bool expected) =>
        WritesIn(CSharpSyntaxTree.ParseText(source)).Any().Should().Be(expected);

    private static IEnumerable<SyntaxNode> WritesIn(SyntaxTree tree) =>
        SqlLiterals.In(tree).Where(literal => SqlWrite().IsMatch(literal.Text)).Select(literal => literal.Node)
            .Concat(tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>().Where(IsSetWrite))
            .Concat(tree.GetRoot().DescendantNodes().OfType<ObjectCreationExpressionSyntax>()
                .Where(creation => creation.Type.ToString() == "PeerKeyEntity"));

    /// <summary>A write through the context's set of peer keys: a bulk statement or a tracked change.</summary>
    private static bool IsSetWrite(InvocationExpressionSyntax invocation) =>
        invocation.Expression is MemberAccessExpressionSyntax access
        && SetWriteName().IsMatch(access.Name.Identifier.ValueText)
        && PeerKeySet().IsMatch(access.Expression.ToString());

    [GeneratedRegex(@"\b(INSERT\s+INTO|UPDATE|DELETE\s+FROM)\s+peer_keys\b", RegexOptions.IgnoreCase)]
    private static partial Regex SqlWrite();

    [GeneratedRegex("^(Execute(Update|Delete)(Async)?|Add(Range)?(Async)?|Remove(Range)?|Update(Range)?|Attach(Range)?)$")]
    private static partial Regex SetWriteName();

    [GeneratedRegex(@"\.PeerKeys\b|Set<PeerKeyEntity>\(\)")]
    private static partial Regex PeerKeySet();
}
