using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// Outside <c>MembershipReasons</c>, nothing under <c>src</c> adds, removes, attaches, updates or
/// bulk-writes a member row, its role links or its reasons, through a set, <c>Set&lt;T&gt;()</c>, the
/// context, a navigation or <c>Entry(...).State</c>; names their tables in SQL text; or assigns their
/// columns. A member row is the stored sum of its reasons, so a write anywhere else would leave the
/// two apart. Only the dev snapshot import names <c>DevSnapshotMemberships</c>, which skips the owners
/// lock, the last-owner check and the audit of what a membership holds.
/// </summary>
/// <remarks>
/// Each write is bound (<see cref="EntityWrites"/>), so a member of the same name on another type is not one, and
/// a column is written however the row was reached. Deletions by
/// foreign-key cascade are not writes this guard sees: deleting a tenant (<c>TenantRepository</c>) or a
/// role deletes the rows that hang off it in the database, and each member's reasons and their roles
/// cascade with it, so nothing is left to disagree. Migrations
/// are not scanned: they run once, before any writer, and the backfill is the one that writes reasons.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public partial class MembershipWriteGuardTests
{
    private const string Writer = "src/Infrastructure/Nocturne.Infrastructure.Data/Services/MembershipReasons.cs";
    private const string DevPassThrough = "src/Infrastructure/Nocturne.Infrastructure.Data/Services/DevSnapshotMemberships.cs";
    private const string DevImport = "src/API/Nocturne.API/Controllers/V4/DevOnly/DevAdminController.cs";

    private static readonly EntityWrites Memberships = new(
        typeof(TenantMemberEntity), typeof(TenantMemberRoleEntity), typeof(TenantMemberReasonEntity), typeof(TenantMemberReasonRoleEntity));

    private static readonly string[] Columns =
    [
        "Id", "TenantId", "SubjectId", "DirectPermissions", "Label", "Username", "LimitTo24Hours", "AccessEndsAt",
        "CreatedFromInviteId", "LastUsedAt", "LastUsedIp", "LastUsedUserAgent", "TenantMemberId", "TenantRoleId",
        "TenantMemberReasonId", "Kind", "SourceId", "NextReasonLapseAt",
    ];

    /// <summary>
    /// The writes of row-only state, which no reason carries. An entry names the file and the member
    /// the write sits in, so a new write in a listed file is not covered by its neighbour.
    /// </summary>
    private static readonly string[] Allowed =
    [
        // The per-tenant display name is the row's own, not access.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/TenantMembershipRepository.cs: TenantMembershipRepository.SetUsernameAsync",
        // The last-used stamp outlives the request in one statement, and is not access.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/TenantMembershipRepository.cs: TenantMembershipRepository.RecordUseAsync",
        // The startup copy of a subject's username onto its membership: the row's own display name, written
        // only where the tenant has no other claim on it, in one statement. Its reads name the table too.
        "src/API/Nocturne.API/Services/Auth/MemberUsernameBackfill.cs: MemberUsernameBackfill.CopySql",
        "src/API/Nocturne.API/Services/Auth/MemberUsernameBackfill.cs: MemberUsernameBackfill.SkippedSql",
        "src/API/Nocturne.API/Services/Auth/MemberUsernameBackfill.cs: MemberUsernameBackfill.TenantsWithWorkSql",
    ];

    /// <summary>The columns that say whose membership a row is and of which tenant.</summary>
    private static readonly string[] MembershipKeys = ["SubjectId", "TenantId"];

    private static bool IsScanned(string path) => path != Writer && !path.Contains("/Migrations/", StringComparison.Ordinal);

    private static readonly AllowlistFence Writes = new(
        "a membership is the stored sum of its reasons; change it through MembershipReasons",
        Allowed,
        (compilation, source) => IsScanned(source.Path) ? WritingMembers(compilation, source) : MemberUses.None);

    /// <summary>
    /// A membership moved to another subject or tenant ends one membership and starts another, which
    /// only the writer records, so no entry in <see cref="Allowed"/> may cover it.
    /// </summary>
    private static readonly AllowlistFence Moves = new(
        "a membership that changes hands is removed and added through MembershipReasons",
        Array.Empty<string>(),
        (compilation, source) => IsScanned(source.Path) ? ColumnWrites(compilation, source, MembershipKeys) : MemberUses.None);

    private static readonly AllowlistFence DevPassThroughs = new(
        "the dev pass-through skips the owners lock, the last-owner check and the audit of what a membership holds",
        [DevImport],
        (compilation, source) =>
        {
            var named = source.Path == DevPassThrough ? MemberUses.None : compilation.MembersNaming(source, [typeof(DevSnapshotMemberships)]);
            return new(named.Members.Count > 0 ? [source.Path] : [], named.Unbound);
        });

    [Fact]
    public void OnlyTheWriterWritesAMembership()
    {
        Writes.ShouldAdmitOnlyTheListed();
        Writes.ShouldHaveNoStaleEntry();
    }

    [Fact]
    public void NothingMovesAMembershipToAnotherSubjectOrTenant() => Moves.ShouldAdmitOnlyTheListed();

    [Fact]
    public void OnlyTheDevSnapshotImportNamesTheDevPassThrough()
    {
        DevPassThroughs.ShouldAdmitOnlyTheListed();
        DevPassThroughs.ShouldHaveNoStaleEntry();
    }

    [Fact]
    public void TheExemptFilesExist() =>
        RepoSources.Src.Select(s => s.Path).Should().Contain([Writer, DevPassThrough, DevImport], "the guard names them by path");

    private const string Usings = """
        global using Microsoft.EntityFrameworkCore;
        global using Nocturne.Infrastructure.Data;
        global using Nocturne.Infrastructure.Data.Entities;
        global using Nocturne.Infrastructure.Data.Services;
        global using Db = Nocturne.Infrastructure.Data.NocturneDbContext;
        """;

    [Theory]
    [InlineData("class C { async Task M(Db db) { var ms = await db.TenantMembers.ToListAsync(); ms[0].SubjectId = default; } }", true)]
    [InlineData("class C { async Task M(Db db) { var m = await db.TenantMembers.FirstAsync(); m.TenantId = default; } }", true)]
    [InlineData("class C { void M(TenantMemberEntity m) { m.SubjectId = default; } }", true)]
    [InlineData("class C { TenantMemberEntity Find() => null!; void M() { Find().SubjectId = default; } }", true)]
    [InlineData("class C { void M(TenantMemberRoleEntity r) { r.TenantMember!.SubjectId = default; } }", true)]
    [InlineData("class C { Task M(Db db) => db.TenantMembers.ExecuteUpdateAsync(s => s.SetProperty(m => m.SubjectId, default(Guid))); }", true)]
    [InlineData("class C { void M(Db db, SubjectRoleEntity r) { db.TenantMembers.Load(); r.SubjectId = default; } }", false)]
    [InlineData("class C { object M() => new TenantMemberEntity { SubjectId = default }; }", false)]
    [InlineData("class C { async Task M(Db db) { var m = await db.TenantMembers.FirstAsync(); m.Label = null; } }", false)]
    public void DetectsAMembershipMoved(string source, bool expected) => Detects(Moves, source, expected);

    [Theory]
    [InlineData("class C { void M(Db db, TenantMemberEntity m) => db.TenantMembers.Add(m); }")]
    [InlineData("class C { void M(Db db, List<TenantMemberRoleEntity> m) => db.TenantMemberRoles.RemoveRange(m); }")]
    [InlineData("class C { void M(Db db, TenantMemberReasonEntity r) => db.TenantMemberReasons.Remove(r); }")]
    [InlineData("class C { void M(Db db, TenantMemberReasonRoleEntity r) => db.TenantMemberReasonRoles.Attach(r); }")]
    [InlineData("class C { void M(Db db, TenantMemberEntity x) => db.Set<TenantMemberEntity>().Add(x); }")]
    [InlineData("class C { void M(Db db) { var set = db.TenantMembers; set.Add(null!); } }")]
    [InlineData("class C { void M(Db db) => db.Set<TenantMemberRoleEntity>().Where(x => true).ExecuteDelete(); }")]
    [InlineData("class C { void M(Db db) => db.Add(new TenantMemberRoleEntity()); }")]
    [InlineData("class C { void M(Db db) => db.AddRange(new TenantMemberReasonEntity(), new TenantMemberReasonEntity()); }")]
    [InlineData("class C { void M(Db db) => db.Attach<TenantMemberEntity>(new() { Label = \"x\" }); }")]
    [InlineData("class C { void M(Db db, TenantMemberEntity m) => db.Update(m); }")]
    [InlineData("class C { TenantMemberEntity Find() => null!; void M(Db db) => db.Remove(Find()); }")]
    [InlineData("class C { void M(Db db) { var r = new TenantMemberReasonRoleEntity(); db.Remove(r); } }")]
    [InlineData("class C { async Task M(Db db) { var m = await db.TenantMembers.FirstAsync(); db.Remove(m); } }")]
    [InlineData("class C { async Task M(Db db) { var ms = await db.TenantMemberRoles.ToListAsync(); db.RemoveRange(ms); } }")]
    [InlineData("class C { void M(TenantEntity t) => t.Members.Add(new() { Label = \"x\" }); }")]
    [InlineData("class C { void M(MemberInviteEntity i) => i.CreatedMembers.Add(new() { Label = \"x\" }); }")]
    [InlineData("class C { void M(TenantMemberEntity m, TenantMemberRoleEntity link) => m.MemberRoles.Remove(link); }")]
    [InlineData("class C { void M(TenantMemberEntity m) => m.MemberRoles.Clear(); }")]
    [InlineData("class C { void M(TenantMemberReasonEntity r, TenantMemberReasonRoleEntity rr) => r.ReasonRoles.Add(rr); }")]
    [InlineData("class C { void M(TenantMemberEntity m) { m.MemberRoles = []; } }")]
    [InlineData("class C { void M(Db db, TenantMemberEntity m) { db.Entry(m).State = EntityState.Deleted; } }")]
    [InlineData("class C { void M(Db db, TenantMemberEntity m) { var entry = db.Entry(m); entry.State = EntityState.Deleted; } }")]
    [InlineData("class C { void M(Db db, TenantMemberEntity m) { db.Entry(m).Property(x => x.AccessEndsAt).CurrentValue = null; } }")]
    [InlineData("class C { object M(Db db) => db.TenantMembers.Where(m => true).ExecuteDeleteAsync(); }")]
    [InlineData("class C { object M(Db db) { var q = db.TenantMembers.Where(m => true); return q.ExecuteDeleteAsync(); } }")]
    [InlineData("class C { object M(Db db) => db.TenantMemberRoles.Where(m => true).ExecuteUpdate(s => s.SetProperty(m => m.SysCreatedAt, DateTime.UtcNow)); }")]
    [InlineData("class C { object M(Db db) => db.Database.ExecuteSqlRaw(\"DELETE FROM tenant_members WHERE id = 1\"); }")]
    [InlineData("class C { string M(string k) => $\"UPDATE tenant_member_reasons SET kind = '{k}'\"; }")]
    [InlineData("class C { string M() => \"\"\"\n    INSERT INTO tenant_member_roles VALUES (1)\n    \"\"\"; }")]
    [InlineData("class C { string M() => @\"SELECT * FROM tenant_member_reason_roles\"; }")]
    [InlineData("class C { void M(TenantMemberRoleEntity h) { h.TenantMember!.AccessEndsAt = null; } }")]
    [InlineData("class C { void M(TenantMemberReasonRoleEntity h) { h.TenantMemberReason!.DirectPermissions = null; } }")]
    [InlineData("class C { async Task M(Db db) { var m = await db.TenantMembers.FirstAsync(); m.AccessEndsAt = null; } }")]
    [InlineData("class C { void M(TenantMemberEntity? m) { m?.LimitTo24Hours = false; } }")]
    [InlineData("class C { void M(TenantMemberEntity m) { m.DirectPermissions = null; } }")]
    public void FlagsAMembershipWrite(string source) => Detects(Writes, source, expected: true);

    [Theory]
    [InlineData("class C { object M(Db db) => db.TenantMembers.Where(m => true).ToListAsync(); }")]
    [InlineData("class C { async Task M(Db db) { var m = await db.TenantMembers.FirstAsync(); m.SysUpdatedAt = DateTime.UtcNow; } }")]
    [InlineData("class C { void M(Db db, OAuthGrantEntity g) { _ = db.TenantMembers; g.LimitTo24Hours = true; } }")]
    [InlineData("class C { object M(TenantMemberEntity m) => new TenantMemberEntity { DirectPermissions = m.DirectPermissions }; }")]
    [InlineData("class C { object M(TenantRoleEntity r) => new TenantMemberEntity { MemberRoles = [new TenantMemberRoleEntity { TenantRole = r }] }; }")]
    [InlineData("class C { void M(TenantMemberEntity m) { var inMemory = new List<TenantMemberEntity>(); inMemory.Add(m); } }")]
    [InlineData("class C { void M(Db db) => db.AlertRules.Add(new AlertRuleEntity()); }")]
    [InlineData("class C { async Task M(Db db) { var role = await db.TenantRoles.FirstAsync(); db.TenantRoles.Remove(role); } }")]
    [InlineData("class C { object M(Db db) => db.Subjects.Where(s => !db.TenantMembers.Any(m => m.SubjectId == s.Id)).ExecuteDeleteAsync(); }")]
    [InlineData("[System.ComponentModel.DataAnnotations.Schema.Table(\"tenant_members\")] class C { }")]
    [InlineData("class C { string M() => \"ix_tenant_members_subject_id\"; }")]
    [InlineData("/// <c>tenant_members</c>\nclass C { }")]
    [InlineData("class C { object M(Db db, TenantMemberEntity m) => MembershipReasons.RemoveMemberAsync(db, m); }")]
    public void LeavesAReadOrAWriteThroughTheWriterAlone(string source) => Detects(Writes, source, expected: false);

    [Theory]
    [InlineData("class C { object M() => DevSnapshotMemberships.RestoreAsync(); }", true)]
    [InlineData("using D = Nocturne.Infrastructure.Data.Services.DevSnapshotMemberships;\nclass C { object M() => D.RestoreAsync(); }", true)]
    [InlineData("using static Nocturne.Infrastructure.Data.Services.DevSnapshotMemberships;\nclass C { object M() => RestoreAsync(); }", true)]
    [InlineData("class C { void M() { } }", false)]
    public void DetectsTheDevPassThrough(string source, bool expected) => Detects(DevPassThroughs, source, expected);

    [Theory]
    [InlineData("class C { void M(Missing m, TenantMemberEntity n) => m.AccessEndsAt = null; }")]
    [InlineData("class C { void M(Db db) => db.TenantMembers.AddRange(Missing.Rows()); }")]
    [InlineData("class C { void M(Missing db, TenantMemberEntity n) => db.Entry(n).State = EntityState.Deleted; }")]
    public void AWriteTheScanCannotBindIsReported(string source) =>
        Writes.FoundIn(new SourceFile("src/X.cs", source), Usings).Unbound.Should().ContainSingle();

    private static void Detects(AllowlistFence fence, string source, bool expected)
    {
        var found = fence.FoundIn(new SourceFile("src/X.cs", source), Usings);

        found.Unbound.Should().BeEmpty();
        found.Members.Any().Should().Be(expected);
    }

    private static MemberUses WritingMembers(CSharpCompilation compilation, SourceFile source)
    {
        var model = compilation.GetSemanticModel(source.Tree);
        var rowWrites = !Mentions().IsMatch(source.Text) ? [] : source.Tree.GetRoot().DescendantNodes().Where(node => node switch
        {
            InvocationExpressionSyntax call => Memberships.IsRowWrite(model, call),
            AssignmentExpressionSyntax assignment => Memberships.IsTrackedWrite(model, assignment),
            _ => false,
        });

        return MemberUses.Of(
        [
            new(
                [.. rowWrites.Concat(SqlNaming(source.Tree)).Select(node => $"{source.Path}: {EnclosingMember.Of(node)}")],
                Mentions().IsMatch(source.Text) ? [.. EntityWrites.Unbound(model, source.Tree.GetRoot())] : []),
            ColumnWrites(compilation, source, Columns),
        ]);
    }

    /// <summary>
    /// The files read: those that name a set, a type or a navigation of the rows. One that takes a row from
    /// another type's method into a <c>var</c> and names none of them is not seen.
    /// </summary>
    [GeneratedRegex("Member|ReasonRole|Memberships")]
    private static partial Regex Mentions();

    /// <summary>
    /// The writes of a column of one of the rows. The initializer of a row being created is not one: a new row
    /// is a write where it is added.
    /// </summary>
    private static MemberUses ColumnWrites(CSharpCompilation compilation, SourceFile source, string[] columns)
    {
        if (!Mentions().IsMatch(source.Text))
            return MemberUses.None;

        var model = compilation.GetSemanticModel(source.Tree);
        var uses = new MemberUses([], []);
        foreach (var name in source.Tree.GetRoot().DescendantNodes().OfType<SimpleNameSyntax>().Where(name => columns.Contains(name.Identifier.ValueText)))
        {
            var target = name.Operand();
            if (!target.IsWritten() && !target.IsSetPropertySelector(model)
                || target.Parent is AssignmentExpressionSyntax { Parent: InitializerExpressionSyntax })
                continue;

            if (model.BoundLoosely(name) is not { } symbol)
                uses.Unbound.Add($"{source.Path}: {EnclosingMember.Of(name)}");
            else if (symbol is IPropertySymbol property && Memberships.Is(property.ContainingType))
                uses.Members.Add($"{source.Path}: {EnclosingMember.Of(name)}");
        }

        return uses.Distinct();
    }

    private static IEnumerable<SyntaxNode> SqlNaming(SyntaxTree tree) =>
        tree.GetRoot().DescendantTokens()
            .Where(token => token.Kind() is SyntaxKind.StringLiteralToken or SyntaxKind.InterpolatedStringTextToken
                    or SyntaxKind.SingleLineRawStringLiteralToken or SyntaxKind.MultiLineRawStringLiteralToken
                    or SyntaxKind.Utf8StringLiteralToken
                && Tables().IsMatch(token.ValueText.Length > 0 ? token.ValueText : token.Text)
                && token.Parent?.FirstAncestorOrSelf<AttributeSyntax>() is null)
            .Select(token => token.Parent!);

    [GeneratedRegex(@"\btenant_member(s|_roles|_reasons|_reason_roles)\b")]
    private static partial Regex Tables();
}
