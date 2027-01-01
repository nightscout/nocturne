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

    private static readonly EntityWrites KeyRows = new(typeof(PeerKeyEntity));

    private static readonly AllowlistFence KeyWriters = new(
        "a write to a peer's keys that leaves the peer's row alone is not seen by a refresh or a reinstatement decided before it",
        Writers,
        (compilation, source) => source.Path.StartsWith("src/Infrastructure/Nocturne.Infrastructure.Data.Migrations/", StringComparison.Ordinal)
            ? MemberUses.None
            : WritersIn(compilation, source));

    [Fact]
    public void OnlyTheMembersNamedWriteAPeersKeys()
    {
        KeyWriters.ShouldAdmitOnlyTheListed(
            "write the row in the same transaction, run the path in "
            + "EveryPathThatChangesAPeersKeysChangesTheRevisionOfItsRow, then name the member here");
        KeyWriters.ShouldHaveNoStaleEntry();
    }

    private const string Usings = """
        global using Microsoft.EntityFrameworkCore;
        global using Nocturne.Infrastructure.Data;
        global using Nocturne.Infrastructure.Data.Entities;
        """;

    [Theory]
    [InlineData("class C { object M(DbContext db, Guid id) => db.Database.ExecuteSqlInterpolatedAsync($\"INSERT INTO peer_keys (id) VALUES ({id})\"); }", true)]
    [InlineData("class C { object M(DbContext db) => db.Database.ExecuteSqlRawAsync(\"delete from peer_keys where peer_id = @p\"); }", true)]
    [InlineData("class C { object M(DbContext db) => db.Database.ExecuteSqlRawAsync(\"UPDATE  peer_keys SET retired_at = now()\"); }", true)]
    [InlineData("class C { object M(NocturneDbContext db) => db.PeerKeys.Where(k => k.PeerId == default).ExecuteDeleteAsync(); }", true)]
    [InlineData("class C { object M(NocturneDbContext db) { var keys = db.PeerKeys.Where(k => k.PeerId == default); return keys.ExecuteDeleteAsync(); } }", true)]
    [InlineData("class C { object M(NocturneDbContext db) => db.PeerKeys.ExecuteUpdateAsync(s => s.SetProperty(k => k.RetiredAt, DateTime.UtcNow)); }", true)]
    [InlineData("class C { void M(NocturneDbContext db, PeerKeyEntity key) { db.PeerKeys.Add(key); } }", true)]
    [InlineData("class C { void M(NocturneDbContext db, PeerKeyEntity key) { db.Set<PeerKeyEntity>().Remove(key); } }", true)]
    [InlineData("class C { void M(NocturneDbContext db, PeerKeyEntity key) { db.Remove(key); } }", true)]
    [InlineData("class C { void M(PeerEntity peer, PeerKeyEntity key) { peer.Keys.Remove(key); } }", true)]
    [InlineData("class C { void M(PeerEntity peer) { peer.Keys.Add(new PeerKeyEntity { KeyId = \"k\" }); } }", true)]
    [InlineData("class C { void M(PeerEntity peer) { peer.Keys = []; } }", true)]
    [InlineData("using Row = Nocturne.Infrastructure.Data.Entities.PeerKeyEntity;\nclass C { object M() => new Row(); }", true)]
    [InlineData("class C { PeerKeyEntity M() => new(); }", true)]
    [InlineData("class C { object M(NocturneDbContext db) => db.PeerKeys.AsNoTracking().Where(k => k.PeerId == default).ToListAsync(); }", false)]
    [InlineData("class C { object M(DbContext db) => db.Database.SqlQuery<int>($\"SELECT count(*) FROM peer_keys\").SingleAsync(); }", false)]
    [InlineData("class C { object M(NocturneDbContext db) => db.PeerKeyBlocks.ExecuteDeleteAsync(); }", false)]
    [InlineData("class C { object M(NocturneDbContext db) => db.Peers.ExecuteUpdateAsync(s => s.SetProperty(p => p.SysUpdatedAt, DateTime.UtcNow)); }", false)]
    [InlineData("class C { void M(PeerKeyEntity key) { key.RetiredAt = DateTime.UtcNow; } }", true)]
    [InlineData("class C { async Task M(NocturneDbContext db) { var key = await db.PeerKeys.FirstAsync(); key.AnnouncedUnderKeyId = null; } }", true)]
    [InlineData("class Other { public DateTime? RetiredAt; } class C { void M(PeerKeyEntity key, Other o) { o.RetiredAt = key.RetiredAt; } }", false)]
    [InlineData("class C { object M(NocturneDbContext db) => db.\\u0050eerKeys.ExecuteDeleteAsync(); }", true)]
    [InlineData("class C { object M(DbContext db) => db.Database.ExecuteSqlRawAsync(\"UPDATE public.peer_keys SET retired_at = now()\"); }", true)]
    [InlineData("class C { object M(DbContext db) => db.Database.ExecuteSqlRawAsync(\"UPDATE \\\"peer_keys\\\" SET retired_at = now()\"); }", true)]
    [InlineData("class C { object M(DbContext db) => db.Database.ExecuteSqlRawAsync(\"INSERT INTO public.\\\"peer_keys\\\" (id) VALUES (@id)\"); }", true)]
    [InlineData("class C { object M(DbContext db) => db.Database.ExecuteSqlRawAsync(\"DELETE FROM \\\"public\\\".\\\"peer_keys\\\"\"); }", true)]
    [InlineData("class C { object M(DbContext db) => db.Database.ExecuteSqlRawAsync(\"DELETE FROM public.peer_key_blocks\"); }", false)]
    [InlineData("class C { object M(DbContext db) => db.Database.ExecuteSqlRawAsync(\"UPDATE \\\"public\\\".\\\"peer_key_blocks\\\" SET key_id = @k\"); }", false)]
    [InlineData("class C { object M(DbContext db) => db.Database.SqlQuery<int>($\"SELECT count(*) FROM public.peer_keys\").SingleAsync(); }", false)]
    [InlineData("class C { void M(PeerEntity peer) { peer.Keys.Clear(); } }", true)]
    [InlineData("class C { object M(NocturneDbContext db) => db.Peers.SelectMany(p => p.Keys).ExecuteDeleteAsync(); }", true)]
    public void DetectsAWriteToAPeersKeys(string source, bool expected)
    {
        var found = KeyWriters.FoundIn(new SourceFile("src/X.cs", source), Usings);

        found.Unbound.Should().BeEmpty();
        found.Members.Should().Equal(expected ? ["src/X.cs: C.M"] : []);
    }

    [Fact]
    public void AWriteTheScanCannotBindIsReported() =>
        KeyWriters.FoundIn(new SourceFile("src/X.cs", "class C { void M(NocturneDbContext db) => db.PeerKeys.AddRange(Missing.Rows()); }"), Usings)
            .Unbound.Should().ContainSingle();

    [Fact]
    public void AMemberThatCallsAWriterOfTheSameFileIsAWriter() =>
        KeyWriters.FoundIn(
                new SourceFile("src/X.cs", """
                    class C
                    {
                        Task Outer(NocturneDbContext db) => Middle(db);
                        Task Middle(NocturneDbContext db) => this.Inner(db);
                        Task Inner(NocturneDbContext db) => db.PeerKeys.ExecuteDeleteAsync();
                        Task Reader(NocturneDbContext db) => db.PeerKeys.ToListAsync();
                        Task Elsewhere(Other o) => o.Inner();
                    }
                    class Other { public Task Inner() => Task.CompletedTask; }
                    """),
                Usings)
            .Members.Should().BeEquivalentTo("src/X.cs: C.Inner", "src/X.cs: C.Middle", "src/X.cs: C.Outer");

    [Fact]
    public void AMemberThatPassesOnAWriterOrCallsOneWithTypeArgumentsIsAWriter() =>
        KeyWriters.FoundIn(
                new SourceFile("src/X.cs", """
                    class C
                    {
                        Task PassesOn(NocturneDbContext db) => RunAsync(db, Inner);
                        Task CallsGeneric(NocturneDbContext db) => Generic<int>(db);
                        Task PassesOnGeneric(NocturneDbContext db) => RunAsync(db, Generic<int>);
                        Task PassesOnReader(NocturneDbContext db) => RunAsync(db, Reader);
                        Task Inner(NocturneDbContext db) => db.PeerKeys.ExecuteDeleteAsync();
                        Task Generic<T>(NocturneDbContext db) => db.PeerKeys.ExecuteDeleteAsync();
                        Task Reader(NocturneDbContext db) => db.PeerKeys.ToListAsync();
                        Task RunAsync(NocturneDbContext db, Func<NocturneDbContext, Task> work) => work(db);
                    }
                    """),
                Usings)
            .Members.Should().BeEquivalentTo(
                "src/X.cs: C.Inner", "src/X.cs: C.Generic", "src/X.cs: C.PassesOn", "src/X.cs: C.CallsGeneric", "src/X.cs: C.PassesOnGeneric");

    /// <summary>
    /// The members of a source that write key rows, and those that call one of them or pass it on: a
    /// private helper's write is its caller's.
    /// </summary>
    private static MemberUses WritersIn(CSharpCompilation compilation, SourceFile source)
    {
        var model = compilation.GetSemanticModel(source.Tree);
        var root = source.Tree.GetRoot();
        var mayNameARow = MayNameAKeyRow(source);
        var constructing = compilation.MembersConstructing(source, typeof(PeerKeyEntity));
        var columns = compilation.MembersWriting(source, KeyRowProperties, symbol => symbol is IPropertySymbol { ContainingType: var type } && KeyRows.Is(type));

        var writers = SqlLiterals.In(source.Tree).Where(literal => SqlWrite().IsMatch(literal.Text)).Select(literal => literal.Node)
            .Concat(!mayNameARow ? [] : root.DescendantNodes().Where(node => node switch
            {
                InvocationExpressionSyntax call => KeyRows.IsRowWrite(model, call),
                AssignmentExpressionSyntax assignment => KeyRows.IsTrackedWrite(model, assignment),
                _ => false,
            }))
            .Select(node => $"{source.Path}: {EnclosingMember.Of(node)}")
            .Concat(constructing.Members)
            .Concat(columns.Members)
            .ToHashSet(StringComparer.Ordinal);

        if (writers.Count > 0)
        {
            var calls = root.DescendantNodes().OfType<SimpleNameSyntax>()
                .SelectMany(name => (model.BoundLoosely(name) as IMethodSymbol)?.DeclaringSyntaxReferences
                    .Where(reference => reference.SyntaxTree == source.Tree)
                    .Select(reference => reference.GetSyntax())
                    .OfType<MethodDeclarationSyntax>()
                    .Select(called => (Caller: $"{source.Path}: {EnclosingMember.Of(name)}", Called: $"{source.Path}: {EnclosingMember.Of(called.ParameterList)}")) ?? [])
                .ToList();

            while (calls.Where(call => writers.Contains(call.Called)).Select(call => call.Caller).Where(writers.Add).ToList().Count > 0)
            {
            }
        }

        return new(
            [.. writers],
            [.. constructing.Unbound, .. columns.Unbound, .. mayNameARow ? EntityWrites.Unbound(model, root) : []]);
    }

    [GeneratedRegex(@"\b(INSERT\s+INTO|UPDATE|DELETE\s+FROM)\s+(""?public""?\.)?""?peer_keys\b", RegexOptions.IgnoreCase)]
    private static partial Regex SqlWrite();

    /// <summary>A file that reaches a key row names its set or its type, or the navigation of a peer it names.</summary>
    private static bool MayNameAKeyRow(SourceFile source) => source.MayName(["Peer"]);
}
