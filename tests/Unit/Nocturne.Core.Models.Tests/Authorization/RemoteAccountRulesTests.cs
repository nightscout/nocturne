using FluentAssertions;
using Nocturne.Core.Models.Authorization;
using Xunit;

namespace Nocturne.Core.Models.Tests.Authorization;

/// <summary>
/// What follows from an account being another server's (<see cref="SubjectKind.Remote"/>): the type
/// its session authenticates as, the scopes that session can resolve to, and that it holds no
/// standing here.
/// </summary>
[Trait("Category", "Unit")]
public class RemoteAccountRulesTests
{
    private static IReadOnlySet<string> Resolve(IEnumerable<string> permissions, params string[] credentialScopes) =>
        MemberScopeResolver.Resolve(
            new HashSet<string>(permissions), AuthType.RemoteSession, new HashSet<string>(credentialScopes));

    public static TheoryData<AuthType> AuthTypes => new(Enum.GetValues<AuthType>());

    [Theory]
    [MemberData(nameof(AuthTypes))]
    public void OnlyASession_OfARemoteAccount_IsARemoteSession(AuthType presented)
    {
        var isSession = presented is AuthType.SessionCookie or AuthType.LegacyJwt or AuthType.RemoteSession;

        SessionCredentials.IsSession(presented).Should().Be(isSession);
        SessionCredentials.TypeFor(presented, SubjectKind.Remote)
            .Should().Be(isSession ? AuthType.RemoteSession : presented);
    }

    [Theory]
    [InlineData(AuthType.SessionCookie)]
    [InlineData(AuthType.LegacyJwt)]
    public void ASession_OfALocalAccount_KeepsItsType(AuthType presented) =>
        SessionCredentials.TypeFor(presented, SubjectKind.Local).Should().Be(presented);

    [Fact]
    public void ARemoteSession_CarriesNoPlatformAdminStanding()
    {
        var auth = new AuthContext { IsAuthenticated = true, AuthType = AuthType.RemoteSession, IsPlatformAdmin = true };

        PlatformAdminCredentials.Carries(auth).Should().BeFalse();
        new SubjectSignInState(IsActive: true, IsPlatformAdmin: true, SubjectKind.Remote).IsActivePlatformAdmin
            .Should().BeFalse("a remote account whose row holds the flag is still no operator of this server");
    }

    [Fact]
    public void ARemoteSession_IsNoUnscopedCredential() =>
        MemberScopeResolver.UnscopedCredentialTypes.Should().NotContain(AuthType.RemoteSession);

    [Fact]
    public void ARemoteSession_OnAMembershipThatHoldsEverything_ResolvesToNoPermissionThatRunsTheSite()
    {
        var resolved = Resolve([Scope.FullAccess]);

        resolved.Should().NotContain(Scope.FullAccess);
        resolved.Should().NotIntersectWith(Scope.AdministrativePermissions);
        resolved.Should().Contain([Scope.GlucoseRead, Scope.TreatmentsReadWrite, Scope.ConnectorsReadWrite, Scope.GoalsWrite, Scope.AlertsReadWrite]);
        Scope.AdministrativePermissions.Should().OnlyContain(
            required => !Scope.Satisfies(resolved, required),
            "a membership row that holds more than a remote account may is read without it");
    }

    public static TheoryData<string> AdministrativeAtoms =>
        new(Scope.AdministrativePermissions.Where(atom => atom != Scope.FullAccess));

    [Theory]
    [MemberData(nameof(AdministrativeAtoms))]
    public void ARemoteSession_NeverResolvesAnAdministrativePermission(string atom)
    {
        var resolved = Resolve([atom, Scope.GlucoseRead]);

        resolved.Should().NotContain(atom);
        Scope.Satisfies(resolved, atom).Should().BeFalse();
        resolved.Should().Contain(Scope.GlucoseRead);
    }

    /// <summary>
    /// The write side refuses what <see cref="Scope.IsDataOnly"/> refuses, and the read side resolves
    /// without it. For every atom a membership can hold, the two agree.
    /// </summary>
    [Fact]
    public void TheBoundOnARemoteSession_AgreesWithWhatAMembershipWriteRefuses()
    {
        foreach (var atom in Scope.PermissionAtoms)
        {
            Resolve([atom]).Contains(atom).Should().Be(
                Scope.IsDataOnly([atom]), $"{atom} is given to a remote account exactly when it is kept on read");
        }
    }

    [Fact]
    public void ARemoteSession_IgnoresTheScopesItsTokenCarries()
    {
        Resolve([Scope.GlucoseRead], Scope.MembersManage, Scope.FullAccess).Should().BeEquivalentTo(
            Resolve([Scope.GlucoseRead]), "its bound is fixed by its kind, not by a claim");
        Resolve([Scope.GlucoseReadWrite]).Should().Contain(Scope.GlucoseReadWrite);
    }

    /// <summary>
    /// The exemption is for a member who runs the site; a row that gives a remote account the owner
    /// role or site settings anyway does not lift its clamp.
    /// </summary>
    [Theory]
    [InlineData(Scope.FullAccess)]
    [InlineData(Scope.TenantSettings)]
    public void ARemoteSession_IsClampedByItsMembership_WhateverItsRowHolds(string held)
    {
        var permissions = new HashSet<string> { held, Scope.GlucoseRead };

        MemberScopeResolver.IsHistoryClamped(false, true, permissions, AuthType.SessionCookie).Should().BeFalse();
        MemberScopeResolver.IsHistoryClamped(false, true, permissions, AuthType.RemoteSession).Should().BeTrue();
        MemberScopeResolver.IsHistoryClamped(false, false, permissions, AuthType.RemoteSession).Should().BeFalse();
    }

    [Fact]
    public void ACredentialThatIsNoRemoteSession_CountsEveryPermission()
    {
        var permissions = new HashSet<string> { Scope.FullAccess };

        foreach (var authType in Enum.GetValues<AuthType>().Except([AuthType.RemoteSession]))
            MemberScopeResolver.CountedPermissions(permissions, authType).Should().BeSameAs(permissions);
    }

    [Fact]
    public void ARemoteSession_OnAMembershipThatGivesNothing_ResolvesToNothing() =>
        Resolve([]).Should().BeEmpty();

    [Theory]
    [InlineData(true, false, false, SubjectKind.Local, true)]
    [InlineData(true, false, false, SubjectKind.Remote, false)]
    [InlineData(false, false, false, SubjectKind.Local, false)]
    [InlineData(true, true, false, SubjectKind.Local, false)]
    [InlineData(true, false, true, SubjectKind.Local, false)]
    public void OnlyAnActiveAccountOfAPersonOfThisServer_HoldsStanding(
        bool isActive, bool isSystem, bool isDemo, SubjectKind kind, bool expected) =>
        SubjectStanding.Holds(isActive, isSystem, isDemo, kind).Should().Be(expected);

    [Fact]
    public void ARemoteAccount_IsNeverAnOwner_WhateverItsRowHolds()
    {
        var owner = new Nocturne.Core.Models.Identity.TenantMemberRoleRecord(
            Guid.CreateVersion7(), "Owner", RoleSeeds.Owner, [Scope.FullAccess]);

        Member(SubjectKind.Local, owner).IsOwner.Should().BeTrue();
        Member(SubjectKind.Remote, owner).IsOwner.Should().BeFalse();
    }

    [Fact]
    public void ARemoteAccountsRow_CountsAsItsDataPermissions_WhereverItIsRead()
    {
        var admin = new Nocturne.Core.Models.Identity.TenantMemberRoleRecord(
            Guid.CreateVersion7(), "Admin", RoleSeeds.Admin, [Scope.MembersManage, Scope.TenantSettings, Scope.GlucoseRead]);
        var remote = Member(SubjectKind.Remote, admin) with { DirectPermissions = [Scope.FullAccess] };

        remote.Holds(Scope.MembersManage).Should().BeFalse();
        remote.Holds(Scope.GlucoseRead).Should().BeTrue();
        remote.EffectivePermissions().Should().NotIntersectWith(Scope.AdministrativePermissions).And.NotContain(Scope.FullAccess);
        remote.HeldReasons.Single().EffectivePermissions(remote.SubjectKind).Should().BeEquivalentTo(remote.EffectivePermissions());
        MemberScopeResolver.IsExemptFromHistoryClamp(remote.EffectivePermissions()).Should().BeFalse();
    }

    [Fact]
    public void AnAccountOfThisServersRow_CountsAsItIsStored()
    {
        string[] stored = [Scope.MembersManage, Scope.FullAccess];

        MemberPermissions.Effective([stored], null, SubjectKind.Local).Should().BeEquivalentTo(stored);
        MemberPermissions.CountedFor(stored, SubjectKind.Local).Should().BeSameAs(stored);
    }

    [Fact]
    public void ARemoteSession_CountsAsARemoteAccount() =>
        MemberScopeResolver.CountedPermissions(new HashSet<string> { Scope.FullAccess }, AuthType.RemoteSession)
            .Should().BeEquivalentTo(MemberPermissions.CountedFor([Scope.FullAccess], SubjectKind.Remote));

    [Theory]
    [InlineData(SubjectKind.Local, RoleSeeds.Admin, true)]
    [InlineData(SubjectKind.Local, RoleSeeds.Owner, true)]
    [InlineData(SubjectKind.Local, RoleSeeds.Viewer, false)]
    [InlineData(SubjectKind.Remote, RoleSeeds.Admin, false)]
    [InlineData(SubjectKind.Remote, RoleSeeds.Owner, false)]
    public void ASeedRoleThatRunsTheSite_CountsOnlyForAnAccountOfThisServer(SubjectKind kind, string slug, bool expected) =>
        TenantOwnership.HoldsAnyOf(kind, [slug], RoleSeeds.Owner, RoleSeeds.Admin).Should().Be(expected);

    private static Nocturne.Core.Models.Identity.TenantMemberRecord Member(
        SubjectKind kind, Nocturne.Core.Models.Identity.TenantMemberRoleRecord role) =>
        new(
            Id: Guid.CreateVersion7(), TenantId: Guid.CreateVersion7(), SubjectId: Guid.CreateVersion7(),
            SubjectName: "Member", SubjectUsername: null, SubjectIsActive: true, IsSystemSubject: false,
            IsDemoSubject: false, SubjectKind: kind, HomeServer: null, IsPlatformAdmin: false, HasConfirmedEmail: false,
            Roles: [role], DirectPermissions: null, Label: null, Username: null, LimitTo24Hours: false,
            AccessEndsAt: null, LastUsedAt: null, CreatedFromInviteId: null, SysCreatedAt: DateTime.UnixEpoch, Reasons: []);
}
