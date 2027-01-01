using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Nocturne.Infrastructure.Data.Entities;
using Liveness = Nocturne.Infrastructure.Data.Extensions.MembershipLiveness;
using Reasons = Nocturne.Infrastructure.Data.Services.MembershipReasons;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// A membership whose reason has lapsed is due, and only a read that recomputes it may select it by
/// its end alone (<c>MembershipLiveness.IsUnended</c>), through <c>MembershipReasons.ReadAllInForceAsync</c>.
/// Any other read that selected by end alone would hand out the access the lapsed reason gave, so an
/// end tested by hand (<c>HasEnded</c> on an <c>AccessEndsAt</c>, or an inline null-or-later test)
/// outside <c>MembershipLiveness</c> is listed with why it may.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class EndOnlyMembershipReadGuardTests
{
    private const string Repositories = "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories";
    private const string MembershipReasons = "src/Infrastructure/Nocturne.Infrastructure.Data/Services/MembershipReasons.cs";
    private const string MembershipLiveness = "src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/MembershipLiveness.cs";

    /// <summary>The reads that recompute a due row they find, each with why it may not wait for the sweep.</summary>
    private static readonly Dictionary<string, string> Readers = new()
    {
        [$"{Repositories}/TenantMembershipRepository.cs: TenantMembershipRepository.ReadSubjectMembershipAsync"] =
            "the membership every authenticated request reads",
        [$"{Repositories}/OAuthGrantRepository.cs: OAuthGrantRepository.FindLiveDirectGrantAsync"] =
            "the membership a request with a direct grant reads beside the grant",
        [$"{Repositories}/TenantMembershipRepository.cs: TenantMembershipRepository.GetMemberAccessAsync"] =
            "the access the hubs re-prove every minute and alert acknowledgements check",
        [$"{Repositories}/TenantMembershipRepository.cs: TenantMembershipRepository.IsMemberAsync"] =
            "the membership a sign-in admits by",
        [$"{Repositories}/TenantMembershipRepository.cs: TenantMembershipRepository.GetMemberRoleNamesAsync"] =
            "the roles an OIDC sign-in puts in its claims",
        [$"{Repositories}/SubjectRepository.cs: SubjectRepository.FindMemberByUsernameAsync"] =
            "the membership a passkey sign-in by username admits by",
        [$"{Repositories}/SubjectRepository.cs: SubjectRepository.FindMembersByConfirmedEmailAsync"] =
            "the memberships an email-code sign-in and account linking admit by",
    };

    private const string AccessEnd = nameof(TenantMemberEntity.AccessEndsAt);

    /// <summary>The members outside the module that recompute on read.</summary>
    private static readonly AllowlistFence Recomputes = new(
        "only the request and sign-in reads recompute a due row they find",
        Readers,
        (compilation, source) => source.Path == MembershipReasons
            ? MemberUses.None
            : compilation.MembersUsing(
                source,
                [ReadInForce, ReadAllInForce],
                symbol => symbol.IsMember(typeof(Reasons), ReadInForce) || symbol.IsMember(typeof(Reasons), ReadAllInForce)));

    private const string ReadInForce = nameof(Reasons.ReadInForceAsync);
    private const string ReadAllInForce = nameof(Reasons.ReadAllInForceAsync);

    private static readonly AllowlistFence SelectsByEndAlone = new(
        "only the read that recomputes a due row selects by the end alone",
        [$"{MembershipReasons}: MembershipReasons.{ReadAllInForce}"],
        AllowlistFence.Using(typeof(Liveness), nameof(Liveness.IsUnended)));

    /// <summary>The ends tested by hand outside <c>MembershipLiveness</c>, each with why it may test the end alone.</summary>
    private static readonly Dictionary<string, string> EndTests = new()
    {
        ["src/API/Nocturne.API/Controllers/V4/Identity/RoleController.cs: RoleController.GetRoles"] =
            "the caller's own membership, which the request's membership read has already recomputed",
        ["src/API/Nocturne.API/Controllers/V4/Analytics/GoalsController.cs: GoalsController.CallerHasOwnerMembershipAsync"] =
            "the caller's own membership, which the request's membership read has already recomputed",
        ["src/API/Nocturne.API/Controllers/V4/Platform/RelayNoticeController.cs: RelayNoticeController.CallerIsOwnerAsync"] =
            "the caller's own membership, which the request's membership read has already recomputed",
        ["src/API/Nocturne.API/Services/Auth/RefusedKeys/RefusedKeyReporter.cs: RefusedKeyReporter.KindOfAsync"] =
            "which words name a key the sign-in has already refused",
        ["src/API/Nocturne.API/Services/Identity/DirectMembership.cs: DirectMembership.ReplaceEndedAsync"] =
            "whether a row has ended and may be replaced; a due row that has not ended is still a member",
        ["src/API/Nocturne.API/Services/Identity/TenantService.cs: TenantService.GetByIdAsync"] =
            "the ended flag the member list shows beside the end it shows",
        ["src/API/Nocturne.API/Services/Identity/TenantService.cs: TenantService.ReasonsOf"] =
            "the ended flag the member list shows beside each reason's own end",
        ["src/API/Nocturne.API/Services/Identity/TenantService.cs: TenantService.DirectLiftsTeamLimit"] =
            "which reasons the member list's note on a lifted limit names, not whether the row is a member",
        [$"{Repositories}/TenantMembershipRepository.cs: TenantMembershipRepository.DirectInForce"] =
            "whether the direct reason itself is in force, so a person is not let in directly twice and an invite gives no more than its maker holds; access checks keep IsMemberAsync",
        [$"{Repositories}/TenantMembershipRepository.cs: TenantMembershipRepository.MembershipRow.FactsUnderLocks"] =
            "each reason's own end, which sums a due row as its recompute would, under locks a recompute would take its own out of order with",
        [$"{Repositories}/TenantMembershipRepository.cs: TenantMembershipRepository.ListSourcesOfSubjectAsync"] =
            "which reasons in force say where a live membership comes from, for a People query's source filter, not whether the row is a member",
        [$"{Repositories}/TenantMembershipRepository.cs: TenantMembershipRepository.StageSetTeamReasonAsync"] =
            "whether one team reason's own end had passed and its new grant's has not, which the history states as access again, not whether the row is a member",
        [$"{Repositories}/MembershipReasonColumns.cs: MembershipReasonColumns.DirectAccess"] =
            "the direct reason's own end, which decides what the member may give, not whether the row is a member",
        [$"{Repositories}/TeamRepository.Access.cs: TeamRepository.ListAccessOfTenantAsync"] =
            "a team's access to a site, not a membership",
        [$"{Repositories}/TeamRepository.Access.cs: TeamRepository.LockAccessEditAsync"] =
            "the end of a team's access that its editor saw, not a membership",
        [$"{Repositories}/TeamRepository.Access.cs: TeamRepository.SitesOfAsync"] =
            "a team's access to a site, not a membership",
        [$"{Repositories}/TeamRepository.Access.cs: TeamRepository.WithStaffWaitingLockedAsync"] =
            "a team's access to a site and a staff member's place in the team, which decide who an owner is told waits, not a membership",
        [$"{Repositories}/TeamRepository.Groups.cs: TeamRepository.LockGroupAdditionsAsync"] =
            "a team's access to a site, which a site must hold to be put in a group, not a membership",
        [$"{Repositories}/TeamRepository.Staff.cs: TeamRepository.GetPersonStaffAsync"] =
            "a team's access to a site and a staff member's place in the team, which decide whether the panel says their access ended, not a membership",
        [$"{Repositories}/TeamRepository.Groups.cs: TeamRepository.GroupsOfAsync"] =
            "a team's access to a site, which the group list shows as ended, not a membership",
        [$"{Repositories}/TeamRepository.Groups.cs: TeamRepository.AccessesOutsideGroupsAsync"] =
            "a team's access to a site, which the switch's count leaves out once ended, not a membership",
        [$"{Repositories}/TeamRepository.cs: TeamRepository.GetTeamsAndTheirPeopleAsync"] =
            "a team's access to a site and a member's place in the team, which decide whose rules a staff member's overview judges and for whom, not a membership",
        [$"{Repositories}/TeamRepository.cs: TeamRepository.PeopleOfStaffPlaces"] =
            "a team's access to a site, which a person of a group needs to be counted on a staff member's tab or under a wall's heading, not a membership",
        [$"{Repositories}/TeamReasonChanges.cs: TeamReasonChanges.SyncAsync"] =
            "whether one team reason has lapsed, which is left in place, or would be added already ended, not whether the row is a member",
        ["src/Infrastructure/Nocturne.Infrastructure.Data/Services/TeamReasons.cs: TeamReasons.OwnsAsync"] =
            "whether the direct reason, or the row that stands for it, still gives the owner role, not whether the row is a member",
        ["src/Core/Nocturne.Core.Models/Identity/MembershipSum.cs: MembershipSum.InForceAt"] =
            "a reason's own end: the rule that decides which reasons are in force",
        ["src/Infrastructure/Nocturne.Infrastructure.Data/Services/TeamAccessRules.cs: TeamAccessRules.Refusal"] =
            "a grant's chosen end against the latest end its link allows, not liveness",
    };

    private static readonly AllowlistFence EndsTestedByHand = new(
        "an end tested by hand hands out the access a lapsed reason gave",
        EndTests,
        (compilation, source) => source.Path == MembershipLiveness || !source.MayName([AccessEnd])
            ? MemberUses.None
            : EndTestsIn(compilation, source));

    [Fact]
    public void OnlyTheRequestAndSignInReadsRecomputeOnRead()
    {
        Recomputes.ShouldAdmitOnlyTheListed();
        Recomputes.ShouldHaveNoStaleEntry();
    }

    [Fact]
    public void OnlyTheReadThatRecomputesSelectsByEndAlone()
    {
        SelectsByEndAlone.ShouldAdmitOnlyTheListed();
        SelectsByEndAlone.ShouldHaveNoStaleEntry();
    }

    [Fact]
    public void EveryEndTestedByHandIsListed()
    {
        EndsTestedByHand.ShouldAdmitOnlyTheListed("list it with why it may test the end alone");
        EndsTestedByHand.ShouldHaveNoStaleEntry();
    }

    private const string Usings = """
        global using Microsoft.EntityFrameworkCore;
        global using Nocturne.Infrastructure.Data.Entities;
        global using Nocturne.Infrastructure.Data.Extensions;
        global using Nocturne.Infrastructure.Data.Services;
        """;

    [Theory]
    [InlineData("class C { object M() => MembershipReasons.ReadInForceAsync<int>(); }", true)]
    [InlineData("using static Nocturne.Infrastructure.Data.Services.MembershipReasons;\nclass C { object M() => ReadInForceAsync<int>(); }", true)]
    [InlineData("using R = Nocturne.Infrastructure.Data.Services.MembershipReasons;\nclass C { object M() => R.ReadAllInForceAsync(); }", true)]
    [InlineData("class Other { public void ReadInForceAsync() { } } class C { void M(Other o) => o.ReadInForceAsync(); }", false)]
    public void TheGuardSeesARecomputingRead(string source, bool expected) => Finds(Recomputes, source, expected);

    [Theory]
    [InlineData("class C { object M(IQueryable<TenantMemberEntity> q) => q.Where(MembershipLiveness.IsUnended(default)); }", true)]
    [InlineData("using static Nocturne.Infrastructure.Data.Extensions.MembershipLiveness;\nclass C { object M(IQueryable<TenantMemberEntity> q) => q.Where(IsUnended(default)); }", true)]
    [InlineData("class C { /// <see cref=\"MembershipLiveness.IsUnended\"/>\n void M() { } }", false)]
    [InlineData("class C { object M(IQueryable<TenantMemberEntity> q) => q.LiveAt(default); }", false)]
    public void TheGuardSeesASelectionByEndAlone(string source, bool expected) => Finds(SelectsByEndAlone, source, expected);

    [Theory]
    [InlineData("class C { bool M(TenantMemberEntity m, DateTime now) => !MembershipLiveness.HasEnded(m.AccessEndsAt, now); }", true)]
    [InlineData("using static Nocturne.Infrastructure.Data.Extensions.MembershipLiveness;\nclass C { bool M(TenantMemberEntity? m, DateTime now) => HasEnded(m?.AccessEndsAt, now); }", true)]
    [InlineData("class C { object M(IQueryable<TenantMemberEntity> q, DateTime now) => q.Where(m => m.AccessEndsAt == null || m.AccessEndsAt > now); }", true)]
    [InlineData("class C { bool M(TenantMemberEntity m, DateTime now) => m.AccessEndsAt is null || m.AccessEndsAt > now; }", true)]
    [InlineData("class C { bool M(TenantMemberEntity m, DateTime now) => m.AccessEndsAt is not { } end || end > now; }", true)]
    [InlineData("class C { object M(IQueryable<TenantMemberEntity> q, DateTime now) => q.Where(m => m.AccessEndsAt <= now); }", true)]
    [InlineData("class C { bool M(TenantMemberEntity m, DateTime now) => m.AccessEndsAt!.Value <= now; }", true)]
    [InlineData("class C { bool M((Guid Id, DateTime? AccessEndsAt) row, DateTime now) => row.AccessEndsAt <= now; }", true)]
    [InlineData("class C { bool M(TenantMemberEntity m, DateTime now) => m is { AccessEndsAt: null } || m.AccessEndsAt.HasValue; }", false)]
    [InlineData("class C { bool M(TenantMemberEntity m, bool other) => other || m.AccessEndsAt is not null; }", false)]
    [InlineData("class C { object M(IQueryable<TenantMemberEntity> q, DateTime now) => q.LiveAt(now); }", false)]
    [InlineData("class C { bool M(DateTime? end, DateTime now) => MembershipLiveness.HasEnded(end, now); }", false)]
    [InlineData("class C { bool M(TenantMemberEntity m, DateTime? end) => m.AccessEndsAt != end; }", false)]
    [InlineData("class Mine { public static bool HasEnded(DateTime? end) => true; } class C { bool M(TenantMemberEntity m) => Mine.HasEnded(m.AccessEndsAt); }", false)]
    public void TheGuardSeesAnEndTestedByHand(string source, bool expected) => Finds(EndsTestedByHand, source, expected);

    [Fact]
    public void ANameTheScanCannotBindIsReported() =>
        EndsTestedByHand.FoundIn(new SourceFile("src/X.cs", "class C { bool M(Missing m) => m.AccessEndsAt > DateTime.UtcNow; }")).Unbound.Should().NotBeEmpty();

    private static void Finds(AllowlistFence fence, string source, bool expected)
    {
        var found = fence.FoundIn(new SourceFile("src/X.cs", source), Usings);

        found.Unbound.Should().BeEmpty();
        found.Members.Should().Equal(expected ? ["src/X.cs: C.M"] : []);
    }

    private static MemberUses EndTestsIn(CSharpCompilation compilation, SourceFile source)
    {
        var model = compilation.GetSemanticModel(source.Tree);
        var nodes = source.Tree.GetRoot().DescendantNodes().ToList();

        return new(
            [.. nodes.Where(node => node switch
                {
                    InvocationExpressionSyntax { ArgumentList.Arguments: [var first, ..] } call =>
                        IsAccessEnd(model, first.Expression) && model.BoundLoosely(call).IsMember(typeof(Liveness), nameof(Liveness.HasEnded)),
                    BinaryExpressionSyntax either when either.IsKind(SyntaxKind.LogicalOrExpression) => IsNullOrLaterTest(model, either),
                    BinaryExpressionSyntax relational when relational.Kind() is SyntaxKind.LessThanExpression or SyntaxKind.LessThanOrEqualExpression
                        or SyntaxKind.GreaterThanExpression or SyntaxKind.GreaterThanOrEqualExpression =>
                        (IsAccessEnd(model, relational.Left) || IsAccessEnd(model, relational.Right))
                        && !relational.Ancestors().OfType<BinaryExpressionSyntax>().Any(either => IsNullOrLaterTest(model, either)),
                    _ => false,
                })
                .Select(node => $"{source.Path}: {EnclosingMember.Of(node)}")
                .Distinct()],
            [.. nodes.OfType<IdentifierNameSyntax>()
                .Where(name => name.Identifier.ValueText == AccessEnd && model.BoundLoosely(name) is null)
                .Select(name => $"{source.Path}: {EnclosingMember.Of(name)}")]);
    }

    private static bool IsNullOrLaterTest(SemanticModel model, BinaryExpressionSyntax either) =>
        either.IsKind(SyntaxKind.LogicalOrExpression)
        && (IsNullTestOfAccessEnd(model, either.Left) || IsNullTestOfAccessEnd(model, either.Right));

    /// <summary>
    /// The access end of a membership, a reason, a team's access or a grant, or its value: the repository's
    /// types all call it <c>AccessEndsAt</c>, and an anonymous projection or a tuple keeps the name.
    /// </summary>
    private static bool IsAccessEnd(SemanticModel model, ExpressionSyntax expression) => expression switch
    {
        ParenthesizedExpressionSyntax parenthesized => IsAccessEnd(model, parenthesized.Expression),
        PostfixUnaryExpressionSyntax suppressed => IsAccessEnd(model, suppressed.Operand),
        ConditionalAccessExpressionSyntax conditional => IsAccessEnd(model, conditional.WhenNotNull),
        MemberAccessExpressionSyntax { Name.Identifier.ValueText: nameof(Nullable<DateTime>.Value) } value when IsAccessEnd(model, value.Expression) => true,
        MemberAccessExpressionSyntax or MemberBindingExpressionSyntax or IdentifierNameSyntax =>
            model.BoundLoosely(expression) is IPropertySymbol { Name: AccessEnd } or IFieldSymbol { Name: AccessEnd } or IParameterSymbol { Name: AccessEnd },
        _ => false,
    };

    private static bool IsNullTestOfAccessEnd(SemanticModel model, ExpressionSyntax expression) => expression switch
    {
        ParenthesizedExpressionSyntax parenthesized => IsNullTestOfAccessEnd(model, parenthesized.Expression),
        BinaryExpressionSyntax equals when equals.IsKind(SyntaxKind.EqualsExpression) =>
            (IsAccessEnd(model, equals.Left) && equals.Right.IsKind(SyntaxKind.NullLiteralExpression))
            || (IsAccessEnd(model, equals.Right) && equals.Left.IsKind(SyntaxKind.NullLiteralExpression)),
        // "is not null" asks whether there is an end, not whether it has passed.
        IsPatternExpressionSyntax { Pattern: UnaryPatternSyntax { Pattern: ConstantPatternSyntax } } => false,
        IsPatternExpressionSyntax pattern => IsAccessEnd(model, pattern.Expression),
        _ => false,
    };
}
