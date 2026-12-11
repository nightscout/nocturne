using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Infrastructure.Data.Entities;
using Xunit;

namespace Nocturne.API.Tests.Services.Peers;

/// <summary>
/// A refresh or a reinstatement checks signatures against a peer's keys as it read them before it
/// took any lock, and applies the result only if the revision of the peer's row is unchanged. The
/// revision is the row's, so it vouches for the keys only while whatever writes <c>peer_keys</c>
/// writes the peer's row in the same transaction. This names every member that writes the table
/// and every member of the same file that reaches one through a call;
/// <c>EveryPathThatChangesAPeersKeysChangesTheRevisionOfItsRow</c> runs each of those paths.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public partial class PeerKeyWritersGuardTests
{
    private static readonly string[] Writers =
    [
        "src/API/Nocturne.API/Services/Peers/PeerDirectory.cs: PeerDirectory.PinAsync",
        "src/API/Nocturne.API/Services/Peers/PeerDirectory.cs: PeerDirectory.PinKeyAsync",
        "src/API/Nocturne.API/Services/Peers/PeerDirectory.cs: PeerDirectory.ReconcileAsync",
        "src/API/Nocturne.API/Services/Peers/PeerDirectory.cs: PeerDirectory.RefreshAsync",
        "src/API/Nocturne.API/Services/Peers/PeerDirectory.cs: PeerDirectory.RefreshLockedAsync",
        "src/API/Nocturne.API/Services/Peers/PeerDirectory.cs: PeerDirectory.ReinstateAsync",
        "src/API/Nocturne.API/Services/Peers/PeerDirectory.cs: PeerDirectory.RetireKeysNotInAsync",
        "src/API/Nocturne.API/Services/Peers/PeerDirectory.cs: PeerDirectory.StoreAcceptedAsync",
    ];

    /// <summary>The columns of a key row that say which key it is, whether it verifies and where it came from.</summary>
    private static readonly string[] KeyRowProperties =
    [
        nameof(PeerKeyEntity.PeerId), nameof(PeerKeyEntity.KeyId), nameof(PeerKeyEntity.Algorithm), nameof(PeerKeyEntity.PublicJwk),
        nameof(PeerKeyEntity.PinnedAt), nameof(PeerKeyEntity.AnnouncedUnderKeyId), nameof(PeerKeyEntity.RetiredAt),
    ];

    [Fact]
    public void OnlyTheMembersNamedWriteAPeersKeys()
    {
        var writers = RepoSources.Src
            .Where(s => !s.Path.StartsWith("src/Infrastructure/Nocturne.Infrastructure.Data.Migrations/", StringComparison.Ordinal))
            .SelectMany(s => WritersIn(s.Tree).Select(member => $"{s.Path}: {member}"))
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
    [InlineData("class C { void M(PeerKeyEntity key) { key.RetiredAt = now; } }", true)]
    [InlineData("class C { async Task M(Db db) { var key = await db.PeerKeys.FirstAsync(); key.AnnouncedUnderKeyId = null; } }", true)]
    [InlineData("class C { void M(PeerSigningKeyEntity key) { key.RetiredAt = now; } }", false)]
    public void DetectsAWriteToAPeersKeys(string source, bool expected) =>
        WritesIn(CSharpSyntaxTree.ParseText(source)).Any().Should().Be(expected);

    [Fact]
    public void AMemberThatCallsAWriterOfTheSameFileIsAWriter() =>
        WritersIn(CSharpSyntaxTree.ParseText(
                """
                class C
                {
                    Task Outer(Db db) => Middle(db);
                    Task Middle(Db db) => this.Inner(db);
                    Task Inner(Db db) => db.PeerKeys.ExecuteDeleteAsync();
                    Task Reader(Db db) => db.PeerKeys.ToListAsync();
                }
                """))
            .Should().BeEquivalentTo("C.Inner", "C.Middle", "C.Outer");

    /// <summary>
    /// The members of a source that write key rows, and those that call one of them by name: a
    /// private helper's write is its caller's.
    /// </summary>
    private static HashSet<string> WritersIn(SyntaxTree tree)
    {
        var writers = WritesIn(tree).Select(EnclosingMember.Of).ToHashSet();
        var calls = tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Select(call => (Caller: EnclosingMember.Of(call), Called: call.Expression switch
            {
                IdentifierNameSyntax name => name.Identifier.ValueText,
                MemberAccessExpressionSyntax access => access.Name.Identifier.ValueText,
                _ => null,
            }))
            .ToList();

        while (calls.Where(call => writers.Any(writer => writer.EndsWith("." + call.Called, StringComparison.Ordinal)))
               .Select(call => call.Caller).Where(writers.Add).ToList().Count > 0)
        {
        }

        return writers;
    }

    private static IEnumerable<SyntaxNode> WritesIn(SyntaxTree tree) =>
        SqlLiterals.In(tree).Where(literal => SqlWrite().IsMatch(literal.Text)).Select(literal => literal.Node)
            .Concat(tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>().Where(IsSetWrite))
            .Concat(tree.GetRoot().DescendantNodes().OfType<ObjectCreationExpressionSyntax>()
                .Where(creation => creation.Type.ToString() == "PeerKeyEntity"))
            .Concat(MentionsKeyRows().IsMatch(tree.ToString())
                ? tree.GetRoot().DescendantNodes().OfType<AssignmentExpressionSyntax>().Where(SetsAKeyRowProperty)
                : []);

    /// <summary>
    /// An assignment to a member named as a key row's column is, in a source that names key rows
    /// at all. Without the types, a same-named member of something else in such a source reads as one.
    /// </summary>
    private static bool SetsAKeyRowProperty(AssignmentExpressionSyntax assignment) =>
        assignment.Left is MemberAccessExpressionSyntax target && KeyRowProperties.Contains(target.Name.Identifier.ValueText);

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

    [GeneratedRegex(@"\bPeerKeyEntity\b|\.PeerKeys\b")]
    private static partial Regex MentionsKeyRows();
}
