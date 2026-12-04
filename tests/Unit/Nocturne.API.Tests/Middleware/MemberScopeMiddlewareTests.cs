using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Extensions;
using Nocturne.API.Middleware;
using Nocturne.API.Services.Audit;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Nocturne.Infrastructure.Data.Repositories;

namespace Nocturne.API.Tests.Middleware;

public class MemberScopeMiddlewareTests
{
    private readonly Guid _tenantId = Guid.CreateVersion7();
    private readonly Guid _subjectId = Guid.CreateVersion7();

    [Fact]
    public async Task ApiKey_WithScopedGrant_DoesNotGetSuperuserAccess()
    {
        // An owner's api-secret grant scoped to glucose.read only. The owner's "*" membership must
        // not widen it back to superuser.
        var context = await ResolveAsync(OwnerPermissions, [Scope.GlucoseRead], AuthType.ApiKey);

        // Assert: should NOT have superuser wildcard
        var grantedScopes = context.GetGrantedScopes();
        grantedScopes.Should().Contain("glucose.read");
        grantedScopes.Should().NotContain("*");
        grantedScopes.Should().NotContain("treatments.readwrite");

        var permissionTrie = context.GetPermissionTrie();
        permissionTrie.Should().NotBeNull();
        permissionTrie!.Check("api:entries:read").Should().BeTrue();
        permissionTrie.Check("api:treatments:read").Should().BeFalse();
        permissionTrie.Check("*").Should().BeFalse();
    }

    [Fact]
    public async Task ApiKey_WithFullAccessScope_GetsSuperuserAccess()
    {
        // An owner's full-access api-secret — what every uploader configured by the tenant owner
        // carries. Nothing is stripped, so DELETE (RequireScope("*")) keeps working.
        var context = await ResolveAsync(OwnerPermissions, [Scope.FullAccess], AuthType.ApiKey);

        // Assert: full access normalizes to all scopes
        var grantedScopes = context.GetGrantedScopes();
        grantedScopes.Should().Contain("*");

        var permissionTrie = context.GetPermissionTrie();
        permissionTrie.Should().NotBeNull();
        permissionTrie!.Check("*").Should().BeTrue();
    }

    [Fact]
    public async Task InstanceKey_AlwaysGetsSuperuserAccess()
    {
        var (middleware, context) = Build(new AuthContext
        {
            IsAuthenticated = true,
            AuthType = AuthType.InstanceKey,
            SubjectId = _subjectId,
            TenantId = _tenantId,
            Scopes = [], // InstanceKey doesn't carry scopes
        });

        // Act
        await middleware.InvokeAsync(context);

        // Assert: always superuser regardless of scopes
        var grantedScopes = context.GetGrantedScopes();
        grantedScopes.Should().Contain("*");

        var permissionTrie = context.GetPermissionTrie();
        permissionTrie.Should().NotBeNull();
        permissionTrie!.Check("*").Should().BeTrue();
    }

    [Fact]
    public async Task PlatformAccess_AlwaysGetsSuperuserAccess()
    {
        // A platform-admin tenant-access grant (verified + tenant-pinned by
        // PlatformAccessCookieHandler) gets full superuser on the granted tenant,
        // with no membership lookup.
        var (middleware, context) = Build(new AuthContext
        {
            IsAuthenticated = true,
            AuthType = AuthType.PlatformAccess,
            SubjectId = _subjectId,
            TenantId = _tenantId,
            Scopes = [],
        });

        await middleware.InvokeAsync(context);

        var grantedScopes = context.GetGrantedScopes();
        grantedScopes.Should().Contain("*");

        var permissionTrie = context.GetPermissionTrie();
        permissionTrie.Should().NotBeNull();
        permissionTrie!.Check("*").Should().BeTrue();
    }

    [Fact]
    public async Task ApiKey_WithMultipleScopes_GrantsOnlyThoseScopes()
    {
        var context = await ResolveAsync(
            OwnerPermissions, [Scope.GlucoseRead, Scope.TreatmentsReadWrite], AuthType.ApiKey);

        // Assert
        var grantedScopes = context.GetGrantedScopes();
        grantedScopes.Should().Contain("glucose.read");
        grantedScopes.Should().Contain("treatments.readwrite");
        grantedScopes.Should().NotContain("*");
        grantedScopes.Should().NotContain("therapy.read");

        var permissionTrie = context.GetPermissionTrie();
        permissionTrie.Should().NotBeNull();
        permissionTrie!.Check("api:entries:read").Should().BeTrue();
        permissionTrie.Check("api:treatments:read").Should().BeTrue();
        permissionTrie.Check("api:treatments:create").Should().BeTrue();
        permissionTrie.Check("api:profile:read").Should().BeFalse();
    }

    [Fact]
    public async Task TenantMemberWithWildcardRole_GetsSuperuserPermissionTrie()
    {
        // Arrange — a tenant owner whose membership role grants "*", but whose session token
        // carries no scopes. Session tokens are minted from the subject's GLOBAL roles,
        // which are empty for a normal owner (their access comes from tenant membership), so
        // AuthenticationMiddleware leaves an empty PermissionTrie. The superuser branch must
        // rebuild it, or HasPermissions-gated endpoints (the legacy v1 API, e.g. the realtime
        // /api/v1/entries probe) would 403 for the owner on their own tenant.
        using var db = TestDbContextFactory.CreateSqlite();

        // Seeds the default tenant with TestSubjectId as owner (the "*" wildcard role).
        using (var seed = db.CreateContext())
        {
            TestDatabaseSeeder.Seed(seed);
        }

        // Act
        var context = await ResolveAsync(
            db, TestDatabaseSeeder.TestSubjectId, [], AuthType.SessionCookie);

        // Assert — a non-empty wildcard trie so the HasPermissions policy succeeds.
        var permissionTrie = context.GetPermissionTrie();
        permissionTrie.Should().NotBeNull();
        permissionTrie!.IsEmpty.Should().BeFalse();
        permissionTrie.Check("*").Should().BeTrue();

        var grantedScopes = context.GetGrantedScopes();
        grantedScopes!.Should().Contain("*");
    }

    [Fact]
    public async Task OwnerMember_WithNarrowlyScopedOAuthToken_KeepsOnlyTheTokenScopes()
    {
        // A tenant owner who authorized a third-party app for glucose.read only. The owner's
        // membership grants "*", but the access token is the consent boundary: widening to
        // superuser here would hand the app write/delete on every resource.
        var context = await ResolveAsync(
            RoleSeeds.Permissions[RoleSeeds.Owner], [Scope.GlucoseRead]);

        var grantedScopes = context.GetGrantedScopes();
        grantedScopes.Should().Contain(Scope.GlucoseRead);
        grantedScopes.Should().NotContain("*");
        grantedScopes.Should().NotContain(Scope.TreatmentsReadWrite);
        grantedScopes.Should().NotContain(Scope.TherapyReadWrite);

        var permissionTrie = context.GetPermissionTrie();
        permissionTrie.Should().NotBeNull();
        permissionTrie!.Check("api:entries:read").Should().BeTrue();
        permissionTrie.Check("api:entries:create").Should().BeFalse();
        permissionTrie.Check("api:profile:update").Should().BeFalse();
        permissionTrie.Check("*").Should().BeFalse();
    }

    [Fact]
    public async Task OwnerMember_WithFullAccessOAuthToken_StillGetsSuperuser()
    {
        // The same owner consenting to full access keeps superuser: the credential's own scope
        // list is what bounds it, and "*" bounds nothing.
        var context = await ResolveAsync(
            RoleSeeds.Permissions[RoleSeeds.Owner], [Scope.FullAccess]);

        var grantedScopes = context.GetGrantedScopes();
        grantedScopes.Should().Contain("*");

        var permissionTrie = context.GetPermissionTrie();
        permissionTrie.Should().NotBeNull();
        permissionTrie!.Check("*").Should().BeTrue();
    }

    [Fact]
    public async Task OwnerMember_WithNarrowlyScopedDirectGrant_KeepsOnlyTheTokenScopes()
    {
        // Same token, presented as a bearer/?token= direct grant instead of an OAuth JWT. It must
        // resolve to the same narrow scopes it does in the api-secret header (AuthType.ApiKey).
        var context = await ResolveAsync(
            RoleSeeds.Permissions[RoleSeeds.Owner], [Scope.GlucoseRead], AuthType.DirectGrant);

        var grantedScopes = context.GetGrantedScopes();
        grantedScopes.Should().BeEquivalentTo([Scope.GlucoseRead]);
    }

    [Fact]
    public async Task NonOwnerMember_WithDeviceScopedToken_RetainsDeviceScopes()
    {
        // A caretaker running the desktop Companion: the OAuth token carries the device
        // capability scopes, and the caretaker seed role grants the matching permission atoms,
        // so the scope intersection must keep them (they'd otherwise 403 on
        // POST /api/v4/client-devices).
        var context = await ResolveAsync(
            RoleSeeds.Permissions[RoleSeeds.Caretaker], CompanionTokenScopes);

        var grantedScopes = context.GetGrantedScopes();
        grantedScopes.Should().Contain(Scope.DeviceNotify);
        grantedScopes.Should().Contain(Scope.DeviceActuate);
        // Role atoms the token didn't request stay excluded.
        grantedScopes.Should().NotContain(Scope.TreatmentsReadWrite);
        grantedScopes.Should().NotContain("*");
    }

    [Fact]
    public async Task StaleSeedRole_WithoutDeviceAtoms_StillGrantsDeviceScopesFromToken()
    {
        // A tenant seeded before device.notify/device.actuate existed: its persisted caretaker
        // role row lacks the atoms and SeedRolesForTenantAsync never reconciles existing slugs.
        // The scopes are member-personal (the member's own client devices, not patient data), so
        // the middleware must grant them from the token alone — otherwise every pre-existing
        // tenant's members 403 on the client-devices API forever.
        var staleCaretakerPermissions = RoleSeeds
            .Permissions[RoleSeeds.Caretaker]
            .Where(p => !Scope.MemberPersonalScopes.Contains(p))
            .ToList();

        var context = await ResolveAsync(staleCaretakerPermissions, CompanionTokenScopes);

        var grantedScopes = context.GetGrantedScopes();
        grantedScopes.Should().Contain(Scope.DeviceNotify);
        grantedScopes.Should().Contain(Scope.DeviceActuate);
        // The role intersection still applies to everything else.
        grantedScopes.Should().Contain(Scope.GlucoseRead);
        grantedScopes.Should().NotContain(Scope.TreatmentsReadWrite);
        grantedScopes.Should().NotContain("*");
    }

    [Fact]
    public async Task ZeroPermissionMember_WithDeviceScopedToken_DoesNotGetDeviceScopes()
    {
        // The Denied seed role grants nothing. Device scopes must not bypass that: alert
        // actuations reveal patient state, so a member with no permissions at all gets none.
        var context = await ResolveAsync(
            RoleSeeds.Permissions[RoleSeeds.Denied], CompanionTokenScopes);

        var grantedScopes = context.GetGrantedScopes();
        grantedScopes.Should().BeEmpty();
    }

    [Theory]
    [InlineData(AuthType.SessionCookie)]
    [InlineData(AuthType.LegacyJwt)]
    public async Task UnscopedCredential_ForAdminMember_ResolvesTheRoleIncludingAdministration(
        AuthType authType)
    {
        // The real web-app credential shape: no scopes at all, because SessionCookieHandler
        // never sets them and a JWT reaching SessionBearerHandler has no scope claim
        // (OAuthAccessTokenHandler claims those first). Intersecting membership against that empty
        // set 403ed the whole scope-gated surface for every non-owner. Every administration gate
        // (MemberInviteController, RoleController, ShareLinkController, GuestLinkController,
        // AuditController) reads GrantedScopes through Scope.Satisfies.
        var context = await ResolveAsync(
            RoleSeeds.Permissions[RoleSeeds.Admin], [], authType);

        var grantedScopes = context.GetGrantedScopes();
        grantedScopes.Should().NotBeEmpty();

        foreach (var atom in new[]
                 {
                     Scope.MembersManage, Scope.MembersInvite,
                     Scope.RolesManage, Scope.TenantSettings,
                     Scope.SharingManage, Scope.SharingGuest,
                     Scope.AuditRead, Scope.GlucoseReadWrite,
                 })
        {
            Scope.Satisfies(grantedScopes!, atom).Should().BeTrue($"'{atom}' is granted");
        }

        // An Administrator is not a superuser, and audit.manage is Owner-only by design.
        grantedScopes.Should().NotContain(Scope.FullAccess);
        Scope.Satisfies(grantedScopes!, Scope.AuditManage)
            .Should().BeFalse();
    }

    [Fact]
    public async Task UnscopedCredential_RebuildsThePermissionTrieForLegacyEndpoints()
    {
        // The trie drives the HasPermissions policy on v1/v2/v3. An empty resolved scope set left it
        // empty for every non-owner web-app user.
        var context = await ResolveAsync(
            RoleSeeds.Permissions[RoleSeeds.Caretaker], [], AuthType.SessionCookie);

        var permissionTrie = context.GetPermissionTrie();
        permissionTrie.Should().NotBeNull();
        permissionTrie!.Check("api:entries:read").Should().BeTrue();
        permissionTrie.Check("api:treatments:create").Should().BeTrue();
        // Caretaker holds glucose.read, not glucose.readwrite.
        permissionTrie.Check("api:entries:create").Should().BeFalse();
        permissionTrie.Check("*").Should().BeFalse();
    }

    [Fact]
    public async Task UnscopedCredential_WithDeniedRole_ResolvesToNothing()
    {
        // An unscoped credential removes the ceiling, not the membership check.
        var context = await ResolveAsync(
            RoleSeeds.Permissions[RoleSeeds.Denied], [], AuthType.SessionCookie);

        context.Items.Should().ContainKey("GrantedScopes",
            "the middleware has to resolve a scope set, not leave the request unscoped");
        (context.GetGrantedScopes()).Should().BeEmpty();
        (context.GetPermissionTrie())!.IsEmpty.Should().BeTrue();
    }

    [Theory]
    [InlineData(AuthType.OAuthAccessToken)]
    [InlineData(AuthType.DirectGrant)]
    [InlineData(AuthType.ApiKey)]
    public async Task ScopedCredential_ForAdminMember_StaysBoundedByTheGrant(AuthType authType)
    {
        // An OAuth access token, a direct grant and an api-secret header all carry a consent
        // boundary, so an Admin membership must not widen past the scopes the credential presents
        // — administration included, since no client can request an administration atom.
        var context = await ResolveAsync(
            RoleSeeds.Permissions[RoleSeeds.Admin], [Scope.GlucoseReadWrite], authType);

        var grantedScopes = context.GetGrantedScopes();
        grantedScopes.Should().BeEquivalentTo([Scope.GlucoseReadWrite]);
        Scope.Satisfies(grantedScopes!, Scope.MembersManage)
            .Should().BeFalse();
    }

    [Fact]
    public async Task ScopedCredential_ForReadWriteMember_DowngradesToTheGrantedReadScope()
    {
        // A read-only app authorized by a Caretaker: the member holds treatments.readwrite and the
        // token grants treatments.read. SatisfiesScope answers false for the readwrite requirement
        // and normalization adds no read counterpart, so this resolved to NEITHER scope.
        var context = await ResolveAsync(
            RoleSeeds.Permissions[RoleSeeds.Caretaker],
            [Scope.TreatmentsRead],
            AuthType.OAuthAccessToken);

        var grantedScopes = context.GetGrantedScopes();
        grantedScopes.Should().BeEquivalentTo([Scope.TreatmentsRead]);
        grantedScopes.Should().NotContain(Scope.TreatmentsReadWrite);

        var permissionTrie = context.GetPermissionTrie();
        permissionTrie!.Check("api:treatments:read").Should().BeTrue();
        permissionTrie.Check("api:treatments:create").Should().BeFalse();
    }

    [Fact]
    public async Task GuestCredential_ForAdminMember_KeepsOnlyTheGuestLinkScopes()
    {
        // A guest link carries its own read-only scopes and never reaches the membership lookup.
        // Membership must not widen it even when the guest code was activated by a subject who is
        // also an Admin member of the tenant.
        var context = await ResolveAsync(
            RoleSeeds.Permissions[RoleSeeds.Admin], [Scope.GlucoseRead], AuthType.Guest);

        (context.GetGrantedScopes())
            .Should().BeEquivalentTo([Scope.GlucoseRead]);
    }

    [Fact]
    public async Task GuestCredential_StoringHealthRead_ReadsTheAllowedHealthCategoriesButNotFood()
    {
        var context = await ResolveAsync(
            RoleSeeds.Permissions[RoleSeeds.Admin], [Scope.HealthRead], AuthType.Guest);

        var grantedScopes = context.GetGrantedScopes();
        grantedScopes.Should().Contain([Scope.HeartRateRead, Scope.StepCountRead, Scope.SleepRead]);
        grantedScopes.Should().NotContain(Scope.FoodRead);
        grantedScopes.Should().OnlyContain(s => Scope.AllowedGuestScopes.Contains(s));
        Scope.Satisfies(grantedScopes, Scope.FoodRead).Should().BeFalse();
        context.GetPermissionTrie()!.Check("api:food:read").Should().BeFalse();
    }

    [Fact]
    public async Task UnauthenticatedShareRequest_IsLeftUntouched()
    {
        // The public share path resolves its scopes in AuthenticationMiddleware with
        // IsAuthenticated false, so the Public membership never reaches this middleware. A share can
        // therefore never be widened by membership resolution, whatever atoms the Public subject
        // carries.
        var publicScopes = (IReadOnlySet<string>)new HashSet<string> { Scope.GlucoseRead };

        var middleware = new MemberScopeMiddleware(
            _ => Task.CompletedTask, Mock.Of<ITenantMembershipRepository>(), new LastUsedClaims(TimeProvider.System), NullLogger<MemberScopeMiddleware>.Instance);
        var context = new DefaultHttpContext();
        context.Items["AuthContext"] = new AuthContext
        {
            IsAuthenticated = false,
            AuthType = AuthType.None,
            TenantId = TestDatabaseSeeder.TenantId,
        };
        context.Items["GrantedScopes"] = publicScopes;

        await middleware.InvokeAsync(context);

        context.Items["GrantedScopes"].Should().BeSameAs(publicScopes);
    }

    [Theory]
    [InlineData(AuthType.ApiKey)]
    [InlineData(AuthType.DirectGrant)]
    public async Task ViewerMember_WithTreatmentsWriteGrant_LosesTheWriteScope(AuthType authType)
    {
        // A Viewer holding a treatments.readwrite direct grant. The Viewer seed role carries no
        // treatments atom at all, so the grant must not authorize treatment writes — whether the
        // token arrives in the api-secret header (ApiKey) or as Authorization: Bearer / ?token=
        // (DirectGrant). Before this, the header path returned the grant verbatim and the write
        // went through.
        var context = await ResolveAsync(
            RoleSeeds.Permissions[RoleSeeds.Viewer], [Scope.TreatmentsReadWrite], authType);

        // The Viewer's own scopes (glucose.read, reports.read) are not in the grant either, so the
        // intersection is empty.
        var grantedScopes = context.GetGrantedScopes();
        grantedScopes.Should().BeEmpty();

        var permissionTrie = context.GetPermissionTrie();
        permissionTrie.Should().NotBeNull();
        permissionTrie!.Check("api:treatments:create").Should().BeFalse();
    }

    [Theory]
    [InlineData(AuthType.ApiKey)]
    [InlineData(AuthType.DirectGrant)]
    public async Task AdminMember_WithFullAccessGrant_DoesNotKeepTheDeleteScope(AuthType authType)
    {
        // The admin seed role has no "*" atom, so an admin cannot delete through the web UI. A
        // full-access grant they minted resolves the same way: the delete endpoints
        // (RequireScope("*") on DELETE /api/v1|v3/treatments/{id} and friends) stay closed to them.
        // Writes — every uploader's actual traffic — are untouched.
        var context = await ResolveAsync(
            RoleSeeds.Permissions[RoleSeeds.Admin], [Scope.FullAccess], authType);

        var grantedScopes = context.GetGrantedScopes();
        grantedScopes.Should().NotContain(Scope.FullAccess);
        grantedScopes.Should().Contain(Scope.GlucoseReadWrite);
        grantedScopes.Should().Contain(Scope.TreatmentsReadWrite);
        grantedScopes.Should().Contain(Scope.DevicesReadWrite);
    }

    [Fact]
    public async Task SameGrant_ViaApiSecretHeaderAndBearerToken_ResolvesToTheSameScopes()
    {
        // One direct grant row carries both a TokenHash (Bearer / ?token=) and a LegacySecretHash
        // (the SHA-1 api-secret header the field uploaders send), so the same credential reaches
        // MemberScopeMiddleware as either AuthType. Both must resolve identically, or the
        // presentation format picks the privilege level.
        var grantScopes = new List<string> { Scope.TreatmentsReadWrite, Scope.GlucoseReadWrite };

        foreach (var rolePermissions in new[]
                 {
                     OwnerPermissions,
                     RoleSeeds.Permissions[RoleSeeds.Admin],
                     RoleSeeds.Permissions[RoleSeeds.Caretaker],
                     RoleSeeds.Permissions[RoleSeeds.Viewer],
                 })
        {
            var headerScopes = (await ResolveAsync(rolePermissions, grantScopes, AuthType.ApiKey))
                .GetGrantedScopes();
            var bearerScopes = (await ResolveAsync(rolePermissions, grantScopes, AuthType.DirectGrant))
                .GetGrantedScopes();

            headerScopes.Should().BeEquivalentTo(
                bearerScopes,
                "the api-secret header and the bearer token are the same grant");
        }
    }

    [Theory]
    [InlineData(RoleSeeds.Caretaker)]
    [InlineData(RoleSeeds.Clinician)]
    public async Task NonWritingRole_WithFullAccessApiSecret_LosesTheUploadScopes(string roleSlug)
    {
        // The highest-impact narrowing in this change, pinned so it is a decision rather than a
        // surprise. Caretaker holds glucose.read and devices.read — not the readwrite counterparts
        // — and Clinician holds no write atom at all. A full-access api-secret minted by either
        // therefore stops satisfying [RequireScope(GlucoseReadWrite)] on POST /api/v1/entries and
        // [RequireScope(DevicesReadWrite)] on POST /api/v1/devicestatus, which is CGM and loop
        // uploader traffic. Their treatments writes are unaffected for Caretaker, which holds
        // treatments.readwrite.
        //
        // No such grant exists in production today (every direct grant is owner-held), so this is
        // latent rather than a live regression, but minting a key as a Caretaker would hit it.
        var context = await ResolveAsync(
            RoleSeeds.Permissions[roleSlug], [Scope.FullAccess], AuthType.ApiKey);

        var grantedScopes = context.GetGrantedScopes();
        grantedScopes.Should().NotContain(Scope.GlucoseReadWrite);
        grantedScopes.Should().NotContain(Scope.DevicesReadWrite);
        grantedScopes.Should().Contain(Scope.GlucoseRead, "reads are retained");

        var permissionTrie = context.GetPermissionTrie();
        permissionTrie.Should().NotBeNull();
        permissionTrie!.Check("api:entries:create").Should().BeFalse();
        permissionTrie.Check("api:entries:read").Should().BeTrue();
    }

    [Fact]
    public async Task MigratedNightscoutGrant_OnFullAccessMembership_KeepsEveryUploadScope()
    {
        // ConnectorConfigurationService seeds the migrated Nightscout secret with
        // Normalize([health.readwrite]) on the tenant's device subject, whose membership is full
        // access. The grant is intersected with it, and the eight health.readwrite scopes every
        // field uploader writes with must survive.
        var migratedGrantScopes = Scope.Normalize([Scope.HealthReadWrite]).ToList();

        var context = await ResolveAsync(OwnerPermissions, migratedGrantScopes, AuthType.ApiKey);

        var grantedScopes = context.GetGrantedScopes();
        grantedScopes.Should().Contain(Scope.HealthReadWriteExpansion);

        var permissionTrie = context.GetPermissionTrie();
        permissionTrie.Should().NotBeNull();
        permissionTrie!.Check("api:entries:create").Should().BeTrue();
        permissionTrie.Check("api:treatments:create").Should().BeTrue();
        permissionTrie.Check("api:devicestatus:create").Should().BeTrue();
    }

    [Fact]
    public async Task ApiKey_WithNoMembershipRow_GetsNoPermissionTrie()
    {
        // The trie is the carrier the legacy v1/v2/v3 surface authorizes on, so a grant whose
        // subject holds no membership must not have one built from its own scopes.
        using var db = TestDbContextFactory.CreateSqlite();

        using (var seed = db.CreateContext())
        {
            TestDatabaseSeeder.Seed(seed);
        }

        var context = await ResolveAsync(
            db, Guid.CreateVersion7(), [Scope.TreatmentsReadWrite], AuthType.ApiKey);

        var permissionTrie = context.GetPermissionTrie();
        permissionTrie.Should().NotBeNull();
        permissionTrie!.Check("api:treatments:create").Should().BeFalse();
    }

    [Theory]
    [InlineData(AuthType.SessionCookie)]
    [InlineData(AuthType.OAuthAccessToken)]
    [InlineData(AuthType.DirectGrant)]
    [InlineData(AuthType.ApiKey)]
    [InlineData(AuthType.LegacyJwt)]
    public async Task EndedMember_GetsNothingFromTheMembershipOnEveryCredentialHeldToIt(AuthType authType)
    {
        using var db = TestDbContextFactory.CreateSqlite();
        var subjectId = SeedMemberWithRole(
            db, RoleSeeds.Permissions[RoleSeeds.Viewer], accessEndsAt: MembershipNow.AddSeconds(-1));

        var context = await ResolveAsync(db, subjectId, [Scope.GlucoseRead], authType);

        context.GetPermissionTrie()!.Check("api:entries:read").Should().BeFalse();
        context.GetGrantedScopes().Should().NotContain(Scope.FullAccess);
        RequestMembership.Of(context, subjectId, TestDatabaseSeeder.TenantId)!.Membership.Should().BeNull(
            "an ended membership reads as no membership, which AuthenticationMiddleware refuses");
    }

    [Theory]
    [InlineData(AuthType.SessionCookie)]
    [InlineData(AuthType.ApiKey)]
    public async Task MemberWhoseEndIsStillAhead_ResolvesTheirRole(AuthType authType)
    {
        using var db = TestDbContextFactory.CreateSqlite();
        var subjectId = SeedMemberWithRole(
            db, RoleSeeds.Permissions[RoleSeeds.Viewer], accessEndsAt: MembershipNow.AddSeconds(1));

        var context = await ResolveAsync(db, subjectId, [Scope.GlucoseRead], authType);

        context.GetGrantedScopes().Should().Contain(Scope.GlucoseRead);
        RequestMembership.Of(context, subjectId, TestDatabaseSeeder.TenantId)!.Membership!.Access.AccessEndsAt
            .Should().NotBeNull("the request carries the caller's end as its access ceiling");
    }

    [Theory]
    [InlineData(AuthType.SessionCookie)]
    [InlineData(AuthType.OAuthAccessToken)]
    [InlineData(AuthType.DirectGrant)]
    [InlineData(AuthType.ApiKey)]
    public async Task ClampedFollower_IsHistoryClampedOnBothCarriers(AuthType authType)
    {
        using var db = TestDbContextFactory.CreateSqlite();
        var subjectId = SeedMemberWithRole(
            db, RoleSeeds.Permissions[RoleSeeds.Viewer], limitTo24Hours: true);

        var (category, scoped) = await ResolveClampAsync(
            db, subjectId, authType, credentialLimit: false, [Scope.GlucoseRead]);

        category.IsHistoryClamped.Should().BeTrue();
        scoped.HistoryClamped.Should().BeTrue(
            "a context created before authentication reads the clamp once it is resolved");
    }

    [Fact]
    public async Task UnclampedFollower_IsNotHistoryClamped()
    {
        using var db = TestDbContextFactory.CreateSqlite();
        var subjectId = SeedMemberWithRole(db, RoleSeeds.Permissions[RoleSeeds.Viewer]);

        var (category, scoped) = await ResolveClampAsync(
            db, subjectId, AuthType.SessionCookie, credentialLimit: false, []);

        category.IsHistoryClamped.Should().BeFalse();
        scoped.HistoryClamped.Should().BeFalse();
    }

    [Theory]
    [InlineData(RoleSeeds.Owner)]
    [InlineData(RoleSeeds.Admin)]
    public async Task AdministeringMember_WithTheRowFlagSet_IsNotHistoryClamped(string roleSlug)
    {
        using var db = TestDbContextFactory.CreateSqlite();
        var subjectId = SeedMemberWithRole(
            db, RoleSeeds.Permissions[roleSlug], limitTo24Hours: true);

        var (category, scoped) = await ResolveClampAsync(
            db, subjectId, AuthType.SessionCookie, credentialLimit: false, []);

        category.IsHistoryClamped.Should().BeFalse();
        scoped.HistoryClamped.Should().BeFalse();
    }

    [Theory]
    [InlineData(AuthType.OAuthAccessToken)]
    [InlineData(AuthType.DirectGrant)]
    [InlineData(AuthType.ApiKey)]
    public async Task Owner_OnAClampedCredential_IsStillHistoryClamped(AuthType authType)
    {
        // The exemption covers the membership row only; a token the owner limited is a ceiling.
        using var db = TestDbContextFactory.CreateSqlite();
        var subjectId = SeedMemberWithRole(db, OwnerPermissions);

        var (category, scoped) = await ResolveClampAsync(
            db, subjectId, authType, credentialLimit: true, [Scope.GlucoseRead]);

        category.IsHistoryClamped.Should().BeTrue();
        scoped.HistoryClamped.Should().BeTrue();
    }

    [Fact]
    public async Task ApiKey_WithNoMembershipRow_KeepsTheGrantsClamp()
    {
        using var db = TestDbContextFactory.CreateSqlite();
        using (var seed = db.CreateContext())
        {
            TestDatabaseSeeder.Seed(seed);
        }

        var (category, scoped) = await ResolveClampAsync(
            db, Guid.CreateVersion7(), AuthType.ApiKey, credentialLimit: true, [Scope.GlucoseRead]);

        category.IsHistoryClamped.Should().BeTrue();
        scoped.HistoryClamped.Should().BeTrue();
    }

    [Fact]
    public async Task Member_WithNoReasonRows_GivesFromTheRow()
    {
        using var db = TestDbContextFactory.CreateSqlite();
        var end = MembershipNow.AddDays(3);
        var subjectId = SeedMemberWithRole(db, [Scope.GlucoseRead, Scope.MembersInvite], accessEndsAt: end);

        var context = await ResolveAsync(db, subjectId, [], AuthType.SessionCookie);

        context.CallerGrantCeiling().Should().BeEquivalentTo(
            new GrantCeiling(context.GetGrantedScopes(), end, false),
            "a row the reconcile has not reached is its own direct reason");
    }

    [Fact]
    public async Task DirectOnlyMember_ReusesTheResolvedScopesForWhatTheyGive()
    {
        using var db = TestDbContextFactory.CreateSqlite();
        var end = MembershipNow.AddDays(3);
        var subjectId = SeedReasonedMember(db, new DirectSeed([Scope.GlucoseRead, Scope.MembersInvite], true, end), teamPermissions: null);

        var context = await ResolveAsync(db, subjectId, [], AuthType.SessionCookie);

        var ceiling = context.CallerGrantCeiling()!;
        ReferenceEquals(ceiling.Scopes, context.GetGrantedScopes()).Should().BeTrue();
        ceiling.AccessEndsAt.Should().Be(end);
        ceiling.HistoryClamped.Should().BeTrue();
    }

    [Fact]
    public async Task MixedMember_WhoseRowIsNarrowerThanTheDirectReason_GivesNoMoreThanTheRow()
    {
        using var db = TestDbContextFactory.CreateSqlite();
        var rowEnd = MembershipNow.AddDays(2);
        var subjectId = SeedReasonedMember(
            db, new DirectSeed([Scope.GlucoseRead, Scope.TreatmentsRead, Scope.MembersInvite], false, null), [Scope.GlucoseRead]);
        using (var narrowing = db.CreateContext())
        {
            var directRole = narrowing.TenantRoles.Single(r => r.Slug == "direct-role").Id;
            narrowing.TenantMemberRoles.RemoveRange(narrowing.TenantMemberRoles.Where(mr => mr.TenantRoleId == directRole));
            var row = narrowing.TenantMembers.Single(m => m.SubjectId == subjectId);
            row.DirectPermissions = [Scope.MembersInvite];
            row.LimitTo24Hours = true;
            row.AccessEndsAt = rowEnd;
            narrowing.SaveChanges();
        }

        var context = await ResolveAsync(db, subjectId, [], AuthType.SessionCookie);

        var ceiling = context.CallerGrantCeiling()!;
        ceiling.Scopes.Should().BeEquivalentTo(context.GetGrantedScopes());
        ceiling.Scopes.Should().NotContain(Scope.TreatmentsRead);
        ceiling.AccessEndsAt.Should().Be(rowEnd);
        ceiling.HistoryClamped.Should().BeTrue();
    }

    [Fact]
    public async Task MixedMember_GivesFromTheDirectReasonAlone()
    {
        using var db = TestDbContextFactory.CreateSqlite();
        var directEnd = MembershipNow.AddDays(3);
        var subjectId = SeedReasonedMember(
            db, new DirectSeed([Scope.GlucoseRead, Scope.MembersInvite], LimitTo24Hours: true, directEnd), [Scope.TreatmentsRead]);

        var context = await ResolveAsync(db, subjectId, [], AuthType.SessionCookie);

        context.GetGrantedScopes().Should().Contain([Scope.GlucoseRead, Scope.TreatmentsRead, Scope.MembersInvite]);
        var ceiling = context.CallerGrantCeiling()!;
        ceiling.Scopes.Should().Contain([Scope.GlucoseRead, Scope.MembersInvite]).And.NotContain(Scope.TreatmentsRead);
        ceiling.AccessEndsAt.Should().Be(directEnd);
        ceiling.HistoryClamped.Should().BeTrue();
        context.GetAuthContext()!.LimitTo24Hours.Should().BeFalse("the team's reason widens the member's own reading");
    }

    [Theory]
    [InlineData(AuthType.SessionCookie)]
    [InlineData(AuthType.OAuthAccessToken)]
    [InlineData(AuthType.DirectGrant)]
    public async Task TeamOnlyMember_GivesNothing(AuthType authType)
    {
        using var db = TestDbContextFactory.CreateSqlite();
        var subjectId = SeedReasonedMember(db, direct: null, [Scope.GlucoseRead]);

        var context = await ResolveAsync(db, subjectId, [Scope.GlucoseRead], authType);

        context.GetGrantedScopes().Should().Contain(Scope.GlucoseRead);
        context.CallerGrantCeiling().Should().BeNull();
    }

    [Fact]
    public async Task Member_WhoseDirectReasonHasEnded_GivesNothing()
    {
        using var db = TestDbContextFactory.CreateSqlite();
        var subjectId = SeedReasonedMember(
            db, new DirectSeed([Scope.GlucoseRead, Scope.MembersInvite], false, MembershipNow.AddDays(-1)), [Scope.GlucoseRead]);

        var context = await ResolveAsync(db, subjectId, [], AuthType.SessionCookie);

        context.GetGrantedScopes().Should().Contain(Scope.GlucoseRead);
        context.CallerGrantCeiling().Should().BeNull();
    }

    [Theory]
    [InlineData(AuthType.OAuthAccessToken)]
    [InlineData(AuthType.DirectGrant)]
    [InlineData(AuthType.ApiKey)]
    public async Task NarrowCredential_NarrowsWhatTheMemberGives(AuthType authType)
    {
        using var db = TestDbContextFactory.CreateSqlite();
        var subjectId = SeedReasonedMember(
            db, new DirectSeed([Scope.GlucoseRead, Scope.MembersInvite], false, null), [Scope.TreatmentsRead]);

        var context = await ResolveAsync(db, subjectId, [Scope.GlucoseRead], authType);

        context.CallerGrantCeiling()!.Scopes.Should().BeEquivalentTo([Scope.GlucoseRead]);
    }

    [Theory]
    [InlineData(AuthType.OAuthAccessToken)]
    [InlineData(AuthType.DirectGrant)]
    [InlineData(AuthType.ApiKey)]
    public async Task MixedMembersOwnCredential_ReadsTheSum_AndOnlyTheDirectReasonOnceTheTeamReasonIsGone(AuthType authType)
    {
        using var db = TestDbContextFactory.CreateSqlite();
        var subjectId = SeedReasonedMember(
            db, new DirectSeed([Scope.GlucoseRead, Scope.MembersInvite], false, null), [Scope.TreatmentsRead]);
        List<string> credential = [Scope.GlucoseRead, Scope.TreatmentsRead];

        (await ResolveAsync(db, subjectId, credential, authType)).GetGrantedScopes()
            .Should().Contain([Scope.GlucoseRead, Scope.TreatmentsRead]);

        using (var removal = db.CreateContext())
        {
            var teamRole = removal.TenantRoles.Single(r => r.Slug == "team-role").Id;
            removal.TenantMemberRoles.RemoveRange(removal.TenantMemberRoles.Where(mr => mr.TenantRoleId == teamRole));
            removal.TenantMemberReasons.RemoveRange(removal.TenantMemberReasons.Where(
                r => r.Kind == Nocturne.Core.Models.Identity.MembershipReasonKind.Team));
            removal.SaveChanges();
        }

        (await ResolveAsync(db, subjectId, credential, authType)).GetGrantedScopes()
            .Should().Contain(Scope.GlucoseRead).And.NotContain(Scope.TreatmentsRead);
    }

    [Fact]
    public async Task NonMember_GivesFromWhatTheRequestResolved()
    {
        using var db = TestDbContextFactory.CreateSqlite();
        using (var seed = db.CreateContext())
        {
            TestDatabaseSeeder.Seed(seed);
        }

        var context = await ResolveAsync(db, Guid.CreateVersion7(), [Scope.GlucoseRead], AuthType.ApiKey);

        context.Items.Should().NotContainKey("GrantCeiling", "a caller held to no membership gives from what the request resolved");
    }

    [Fact]
    public void Caller_WithNoRecordedCeiling_GivesFromTheSum()
    {
        var context = new DefaultHttpContext();
        context.Items["AuthContext"] = new AuthContext { IsAuthenticated = true, AuthType = AuthType.InstanceKey };
        context.SetGrantedScopes((IReadOnlySet<string>)new HashSet<string> { Scope.FullAccess });

        context.CallerGrantCeiling().Should().BeEquivalentTo(
            new GrantCeiling(context.GetGrantedScopes(), context.CallerAccessEndsAt(), context.IsCallerHistoryClamped()));
    }

    private sealed record DirectSeed(List<string> Permissions, bool LimitTo24Hours, DateTime? AccessEndsAt);

    /// <summary>
    /// Seeds the default tenant plus a member whose row is the sum of a team reason holding
    /// <paramref name="teamPermissions"/>, when given, and a direct reason, when given. Returns the
    /// subject id.
    /// </summary>
    private static Guid SeedReasonedMember(SqliteTestDatabase db, DirectSeed? direct, List<string>? teamPermissions)
    {
        var subjectId = Guid.CreateVersion7();
        var memberId = Guid.CreateVersion7();
        var now = DateTime.UtcNow;
        using var seed = db.CreateContext();
        TestDatabaseSeeder.Seed(seed);

        seed.Subjects.Add(new Nocturne.Infrastructure.Data.Entities.SubjectEntity
        {
            Id = subjectId, Name = "Member", IsActive = true, IsSystemSubject = false,
        });
        seed.TenantMembers.Add(new Nocturne.Infrastructure.Data.Entities.TenantMemberEntity
        {
            Id = memberId, TenantId = TestDatabaseSeeder.TenantId, SubjectId = subjectId,
            LimitTo24Hours = teamPermissions is null && direct is { LimitTo24Hours: true },
            AccessEndsAt = teamPermissions is null ? direct?.AccessEndsAt : null,
        });

        Guid Role(string slug, List<string> permissions)
        {
            var roleId = Guid.CreateVersion7();
            seed.TenantRoles.Add(new Nocturne.Infrastructure.Data.Entities.TenantRoleEntity
            {
                Id = roleId, TenantId = TestDatabaseSeeder.TenantId, Name = slug, Slug = slug,
                Permissions = permissions, IsSystem = false, SysCreatedAt = now, SysUpdatedAt = now,
            });
            seed.TenantMemberRoles.Add(new Nocturne.Infrastructure.Data.Entities.TenantMemberRoleEntity
            {
                Id = Guid.CreateVersion7(), TenantMemberId = memberId, TenantRoleId = roleId, SysCreatedAt = now,
            });
            return roleId;
        }

        void Reason(string kind, Guid roleId, bool limitTo24Hours, DateTime? accessEndsAt)
        {
            Guid? sourceId = null;
            if (kind == Nocturne.Core.Models.Identity.MembershipReasonKind.Team)
            {
                var teamId = Guid.CreateVersion7();
                seed.Teams.Add(new Nocturne.Infrastructure.Data.Entities.TeamEntity
                {
                    Id = teamId, Name = "Team", SysCreatedAt = now, SysUpdatedAt = now,
                });
                sourceId = Guid.CreateVersion7();
                seed.TeamTenantAccess.Add(new Nocturne.Infrastructure.Data.Entities.TeamTenantAccessEntity
                {
                    Id = sourceId.Value, TeamId = teamId, TenantId = TestDatabaseSeeder.TenantId,
                    SysCreatedAt = now, SysUpdatedAt = now,
                });
            }

            var reasonId = Guid.CreateVersion7();
            seed.TenantMemberReasons.Add(new Nocturne.Infrastructure.Data.Entities.TenantMemberReasonEntity
            {
                Id = reasonId, TenantMemberId = memberId, Kind = kind, SourceId = sourceId,
                LimitTo24Hours = limitTo24Hours, AccessEndsAt = accessEndsAt, SysCreatedAt = now, SysUpdatedAt = now,
            });
            seed.TenantMemberReasonRoles.Add(new Nocturne.Infrastructure.Data.Entities.TenantMemberReasonRoleEntity
            {
                Id = Guid.CreateVersion7(), TenantMemberReasonId = reasonId, TenantRoleId = roleId, SysCreatedAt = now,
            });
        }

        if (teamPermissions is not null)
            Reason(Nocturne.Core.Models.Identity.MembershipReasonKind.Team, Role("team-role", teamPermissions), false, null);
        if (direct is not null)
            Reason(Nocturne.Core.Models.Identity.MembershipReasonKind.Direct, Role("direct-role", direct.Permissions),
                direct.LimitTo24Hours, direct.AccessEndsAt);

        seed.SaveChanges();
        return subjectId;
    }

    [Fact]
    public async Task LastUsedWrite_RunsAfterTheRequestScopeIsDisposed_AndReadsNoRequestState()
    {
        using var db = TestDbContextFactory.CreateSqlite();
        var subjectId = SeedMemberWithRole(
            db, RoleSeeds.Permissions[RoleSeeds.Viewer], limitTo24Hours: true);

        var services = new ServiceCollection();
        services.AddSingleton(db.ContextFactory);
        services.AddScoped<IAuditContext, AuditContext>();
        services.AddDataServices();
        services.AddSingleton(AccountLinkRoutes.Off);
        await using var provider = services.BuildServiceProvider();

        var detached = new GatedFactory(provider.GetRequiredService<INocturneDbContextFactory>());
        var members = new SettlingMembers(detached);
        var middleware = new MemberScopeMiddleware(
            _ => Task.CompletedTask, members, new LastUsedClaims(TimeProvider.System), NullLogger<MemberScopeMiddleware>.Instance);

        await using (var request = provider.CreateAsyncScope())
        {
            var context = new DefaultHttpContext { RequestServices = request.ServiceProvider };
            context.Items["AuthContext"] = new AuthContext
            {
                IsAuthenticated = true,
                AuthType = AuthType.SessionCookie,
                SubjectId = subjectId,
                TenantId = TestDatabaseSeeder.TenantId,
                Scopes = [],
            };
            context.Items["GrantedScopes"] = Scope.Normalize([]);
            context.Items["PermissionTrie"] = new PermissionTrie();
            await StoreMembershipAsync(context, new TenantMembershipRepository(request.ServiceProvider.GetRequiredService<INocturneDbContextFactory>(), AccountLinkRoutes.Off), subjectId);

            await middleware.InvokeAsync(context);

            request.ServiceProvider.GetRequiredService<ICategoryReadContext>().IsHistoryClamped
                .Should().BeTrue("the request itself is clamped, so a context reading it would be too");
        }

        detached.Release();
        var writer = await detached.Created.Task.WaitAsync(Eventually.DefaultPatience);

        writer.TenantId.Should().Be(TestDatabaseSeeder.TenantId);
        writer.HistoryClamped.Should().BeFalse();
        writer.IsShareContext.Should().BeFalse();
        writer.AuditContext.Should().BeNull();

        await members.Settled.WaitAsync(Eventually.DefaultPatience);

        using var read = db.CreateContext();
        (await read.TenantMembers.AsNoTracking()
            .Where(tm => tm.SubjectId == subjectId)
            .Select(tm => tm.LastUsedAt)
            .SingleAsync()).Should().NotBeNull("the write lands after the request's scope is gone");
    }

    /// <summary>
    /// Completes <see cref="Settled"/> once the last-used write has returned and released its context,
    /// so a test sharing the one SQLite connection reads and disposes it only after the write is done.
    /// </summary>
    private sealed class SettlingMembers(INocturneDbContextFactory contexts)
        : TenantMembershipRepository(contexts, AccountLinkRoutes.Off)
    {
        private readonly TaskCompletionSource _settled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Settled => _settled.Task;

        public override async Task RecordUseAsync(
            Guid tenantId, Guid memberId, DateTime at, string? ipAddress, string? userAgent, CancellationToken ct)
        {
            try
            {
                await base.RecordUseAsync(tenantId, memberId, at, ipAddress, userAgent, ct);
                _settled.TrySetResult();
            }
            catch (Exception ex)
            {
                _settled.TrySetException(ex);
                throw;
            }
        }
    }

    /// <summary>
    /// Holds a tenant-pinned create until <see cref="Release"/>, so the write runs after the request
    /// scope is disposed, and hands back the context it created.
    /// </summary>
    private sealed class GatedFactory(INocturneDbContextFactory inner) : INocturneDbContextFactory
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<NocturneDbContext> Created { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => _gate.SetResult();

        public async ValueTask<NocturneDbContext> CreateForTenantAsync(Guid tenantId, CancellationToken ct = default)
        {
            await _gate.Task;
            var context = await inner.CreateForTenantAsync(tenantId, ct);
            Created.SetResult(context);
            return context;
        }

        public ValueTask<NocturneDbContext> CreateAsync(CancellationToken ct = default) =>
            throw new NotSupportedException();

        public ValueTask<NocturneDbContext> CreateForSubjectAsync(Guid subjectId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public ValueTask<NocturneDbContext> CreatePlatformAsync(CancellationToken ct = default) =>
            throw new NotSupportedException();

        public ValueTask<NocturneDbContext> CreateSystemPinnedAsync(Guid tenantId, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    /// <summary>
    /// Runs the middleware with a real <see cref="ICategoryReadContext"/> and returns it with a context
    /// opened before the middleware ran that reads it, as one from the request's factory does.
    /// </summary>
    private static async Task<(CategoryReadContext Category, NocturneDbContext Scoped)> ResolveClampAsync(
        SqliteTestDatabase db,
        Guid subjectId,
        AuthType authType,
        bool credentialLimit,
        List<string> tokenScopes)
    {
        var category = new CategoryReadContext();
        var scoped = db.CreateContext();
        scoped.ReadingFrom(reader: category);
        var services = new ServiceCollection();
        services.AddSingleton<ICategoryReadContext>(category);
        services.AddSingleton(db.ContextFactory.AsNocturneFactory());
        using var provider = services.BuildServiceProvider();

        var context = new DefaultHttpContext { RequestServices = provider };
        context.Items["AuthContext"] = new AuthContext
        {
            IsAuthenticated = true,
            AuthType = authType,
            SubjectId = subjectId,
            TenantId = TestDatabaseSeeder.TenantId,
            Scopes = tokenScopes,
            LimitTo24Hours = credentialLimit,
        };
        context.Items["GrantedScopes"] = Scope.Normalize(tokenScopes);
        context.Items["PermissionTrie"] = new PermissionTrie();
        await StoreMembershipAsync(context, new TenantMembershipRepository(db.ContextFactory.AsNocturneFactory(), AccountLinkRoutes.Off), subjectId);

        var middleware = new MemberScopeMiddleware(
            _ => Task.CompletedTask, Mock.Of<ITenantMembershipRepository>(), new LastUsedClaims(TimeProvider.System), NullLogger<MemberScopeMiddleware>.Instance);
        await middleware.InvokeAsync(context);

        return (category, scoped);
    }

    /// <summary>
    /// Seeds a member holding <paramref name="rolePermissions"/> on a database of its own, then
    /// runs the middleware for a credential carrying <paramref name="tokenScopes"/>.
    /// </summary>
    private static async Task<DefaultHttpContext> ResolveAsync(
        List<string> rolePermissions,
        List<string> tokenScopes,
        AuthType authType = AuthType.OAuthAccessToken)
    {
        using var db = TestDbContextFactory.CreateSqlite();
        var subjectId = SeedMemberWithRole(db, rolePermissions);
        return await ResolveAsync(db, subjectId, tokenScopes, authType);
    }

    /// <summary>
    /// Runs the middleware over <paramref name="db"/> for a request authenticated as
    /// <paramref name="authType"/> whose credential carries <paramref name="tokenScopes"/>, as
    /// AuthenticationMiddleware would leave it, and returns the request it resolved. The service provider is disposed before returning, so the
    /// caller asserts on <c>HttpContext.Items</c> alone.
    /// </summary>
    private static async Task<DefaultHttpContext> ResolveAsync(
        SqliteTestDatabase db,
        Guid subjectId,
        List<string> tokenScopes,
        AuthType authType)
    {
        var services = new ServiceCollection();
        services.AddSingleton(db.ContextFactory.AsNocturneFactory());
        using var provider = services.BuildServiceProvider();

        var context = new DefaultHttpContext { RequestServices = provider };
        context.Items["AuthContext"] = new AuthContext
        {
            IsAuthenticated = true,
            AuthType = authType,
            SubjectId = subjectId,
            TenantId = TestDatabaseSeeder.TenantId,
            Scopes = tokenScopes,
        };
        context.Items["GrantedScopes"] = Scope.Normalize(tokenScopes);
        context.Items["PermissionTrie"] = new PermissionTrie();
        await StoreMembershipAsync(context, new TenantMembershipRepository(db.ContextFactory.AsNocturneFactory(), AccountLinkRoutes.Off), subjectId);

        var middleware = new MemberScopeMiddleware(
            _ => Task.CompletedTask, Mock.Of<ITenantMembershipRepository>(), new LastUsedClaims(TimeProvider.System), NullLogger<MemberScopeMiddleware>.Instance);
        await middleware.InvokeAsync(context);

        return context;
    }

    /// <summary>Reads the subject's membership as <see cref="AuthenticationMiddleware"/> does and leaves it on the request.</summary>
    private static async Task StoreMembershipAsync(
        HttpContext context, ITenantMembershipRepository members, Guid subjectId)
    {
        var (membership, _) = await RequestMembership.ReadAsync(
            members, subjectId, TestDatabaseSeeder.TenantId, MembershipNow, CancellationToken.None);
        membership.StoreOn(context);
    }

    /// <summary>The instant the request's membership read judges end dates at.</summary>
    private static readonly DateTime MembershipNow = new(2026, 11, 22, 9, 0, 0, DateTimeKind.Utc);

    /// <summary>The owner seed role's permissions (the "*" wildcard).</summary>
    private static List<string> OwnerPermissions =>
        RoleSeeds.Permissions[RoleSeeds.Owner];

    /// <summary>The desktop Companion's device-flow token scopes.</summary>
    private static readonly List<string> CompanionTokenScopes =
    [
        Scope.GlucoseRead, Scope.TherapyRead, Scope.DevicesRead,
        Scope.DeviceNotify, Scope.DeviceActuate,
    ];

    /// <summary>
    /// Seeds the default tenant plus a non-owner member holding a single role with the given
    /// permission atoms. Returns the member's subject id.
    /// </summary>
    private static Guid SeedMemberWithRole(
        SqliteTestDatabase db, List<string> rolePermissions, bool limitTo24Hours = false, DateTime? accessEndsAt = null)
    {
        var subjectId = Guid.CreateVersion7();
        using var seed = db.CreateContext();
        TestDatabaseSeeder.Seed(seed);

        seed.Subjects.Add(new Nocturne.Infrastructure.Data.Entities.SubjectEntity
        {
            Id = subjectId,
            Name = "Member",
            IsActive = true,
            IsSystemSubject = false,
        });
        var memberId = Guid.CreateVersion7();
        seed.TenantMembers.Add(new Nocturne.Infrastructure.Data.Entities.TenantMemberEntity
        {
            Id = memberId,
            TenantId = TestDatabaseSeeder.TenantId,
            SubjectId = subjectId,
            LimitTo24Hours = limitTo24Hours,
            AccessEndsAt = accessEndsAt,
        });
        var roleId = Guid.CreateVersion7();
        seed.TenantRoles.Add(new Nocturne.Infrastructure.Data.Entities.TenantRoleEntity
        {
            Id = roleId,
            TenantId = TestDatabaseSeeder.TenantId,
            Name = "Member Role",
            Slug = "member-role",
            Permissions = rolePermissions,
            IsSystem = true,
            SysCreatedAt = DateTime.UtcNow,
            SysUpdatedAt = DateTime.UtcNow,
        });
        seed.TenantMemberRoles.Add(new Nocturne.Infrastructure.Data.Entities.TenantMemberRoleEntity
        {
            Id = Guid.CreateVersion7(),
            TenantMemberId = memberId,
            TenantRoleId = roleId,
            SysCreatedAt = DateTime.UtcNow,
        });
        seed.SaveChanges();
        return subjectId;
    }

    private (MemberScopeMiddleware middleware, DefaultHttpContext context) Build(AuthContext authContext)
    {
        RequestDelegate next = _ => Task.CompletedTask;

        var middleware = new MemberScopeMiddleware(
            next, Mock.Of<ITenantMembershipRepository>(), new LastUsedClaims(TimeProvider.System), NullLogger<MemberScopeMiddleware>.Instance);

        var context = new DefaultHttpContext();
        context.Items["AuthContext"] = authContext;

        return (middleware, context);
    }
}
