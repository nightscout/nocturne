using Nocturne.Tests.Shared.Infrastructure;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Hubs;
using Nocturne.API.Middleware.Handlers;
using Nocturne.API.Services.Identity;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Xunit;
using Nocturne.API.Services.Auth;
using Nocturne.Infrastructure.Data.Repositories;

namespace Nocturne.API.Tests.Services.Identity;

/// <summary>
/// Covers the in-band hub token authorization used by <c>DataHub.Authorize</c> and
/// <c>AlarmHub.Subscribe</c>: OAuth JWTs (the desktop Companion's device-flow tokens) must be
/// validated, tenant-pinned to the connection, and scope-checked; legacy opaque tokens are pinned to
/// the connection's tenant by an explicit membership row and scoped by that membership;
/// <c>noc_</c> direct grants are read out of a real <c>oauth_grants</c> store, so the tenant the
/// lookup is pinned to is what decides them.
/// </summary>
[Trait("Category", "Unit")]
public class HubTokenAuthorizerTests
{
    // Segment content is irrelevant — the authorizer only counts dots to route to the JWT path.
    private const string JwtShapedToken = "eyJhbGciOi.eyJzdWIiOi.c2ln";
    private const string LegacyToken = "subject-0123456789abcdef";

    /// <summary>The 40-character digest an imported token is matched against, prefix-first.</summary>
    private const string LegacyDigest = "0123456789abcdef0123456789abcdef01234567";
    private const string DirectGrantToken = "noc_abc123def456";

    private static readonly Guid Tenant = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid OtherTenant = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    private static readonly Guid JwtSubject = Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd");

    private readonly Mock<IJwtService> _jwtService = new();
    private readonly Mock<IOAuthTokenRevocationCache> _revocationCache = new();
    private readonly Mock<IOAuthGrantService> _grantService = new();
    private readonly Mock<ITenantMemberService> _memberService = new();
    private readonly IDbContextFactory<NocturneDbContext> _dbContextFactory =
        new ServiceCollection()
            .AddDbContextFactory<NocturneDbContext>(options =>
                options.UseInMemoryDatabase($"HubTokenAuthorizer_{Guid.NewGuid()}"))
            .BuildServiceProvider()
            .GetRequiredService<IDbContextFactory<NocturneDbContext>>();

    // The real validator, not a stub: these tests are this path's coverage for the shared credential
    // chain, and stubbing it would hide the grant and revocation links behind a mock.
    private JwtCredentialValidator CreateCredentialValidator() => new(
        _jwtService.Object,
        _grantService.Object,
        _revocationCache.Object,
        NullLogger<JwtCredentialValidator>.Instance);

    private HubTokenAuthorizer CreateAuthorizer(IConfiguration? configuration = null) => new(
        CreateCredentialValidator(),
        _memberService.Object,
        new OAuthGrantRepository(_dbContextFactory.AsNocturneFactory()),
        TimeProvider.System,
        configuration ?? new ConfigurationBuilder().Build(),
        NullLogger<HubTokenAuthorizer>.Instance);

    /// <summary>
    /// A valid JWT for <see cref="JwtSubject"/>, who is seeded as a superuser member of
    /// <see cref="Tenant"/>. Membership is the ceiling the token's scopes are intersected against, so
    /// it is seeded wide here and re-seeded narrower only by the tests about that intersection.
    /// </summary>
    private void SetupValidJwt(Guid? tenantId, params string[] scopes) =>
        SetupValidJwt(tenantId, grantId: null, scopes);

    private void SetupValidJwt(Guid? tenantId, Guid? grantId, params string[] scopes) =>
        SetupValidJwt(tenantId, grantId, limitTo24Hours: false, scopes);

    private void SetupValidJwt(
        Guid? tenantId, Guid? grantId, bool limitTo24Hours, params string[] scopes)
    {
        SeedMember(Tenant, JwtSubject, Scope.FullAccess);
        _jwtService
            .Setup(s => s.ValidateAccessToken(JwtShapedToken))
            .Returns(JwtValidationResult.Success(new JwtClaims
            {
                SubjectId = JwtSubject,
                TenantId = tenantId,
                GrantId = grantId,
                Scopes = [.. scopes],
                LimitTo24Hours = limitTo24Hours,
                JwtId = "jti-1",
                IssuedAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
            }));
        _revocationCache
            .Setup(c => c.IsRevokedAsync(It.IsAny<string>()))
            .ReturnsAsync(false);
    }

    /// <summary>
    /// Makes <paramref name="subjectId"/> a member of <paramref name="tenantId"/> only: in the store,
    /// where a grant's lookup reads it, and in the member service the JWT path asks.
    /// </summary>
    private void SeedMember(Guid tenantId, Guid subjectId, params string[] rolePermissions) =>
        SeedMember(tenantId, subjectId, limitTo24Hours: false, rolePermissions);

    private void SeedMember(
        Guid tenantId, Guid subjectId, bool limitTo24Hours, params string[] rolePermissions)
    {
        using (var db = _dbContextFactory.CreateDbContext())
        {
            if (db.Subjects.Find(subjectId) is null)
            {
                db.Subjects.Add(new SubjectEntity { Id = subjectId, Name = "Member" });
            }

            db.TenantMembers.Add(new TenantMemberEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                SubjectId = subjectId,
                DirectPermissions = [.. rolePermissions],
                LimitTo24Hours = limitTo24Hours,
            });
            db.SaveChanges();
        }

        _memberService
            .Setup(m => m.GetMemberAccessAsync(
                subjectId, It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, Guid queriedTenant, CancellationToken _) =>
                queriedTenant == tenantId
                    ? new TenantMemberAccess(rolePermissions.ToHashSet(), limitTo24Hours, null)
                    : null);
    }

    private async Task LimitDirectGrantTo24HoursAsync(Guid grantId)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync();
        db.TenantId = Tenant;
        var grant = await db.OAuthGrants.SingleAsync(g => g.Id == grantId);
        grant.LimitTo24Hours = true;
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// Writes a <c>noc_</c> direct grant for <see cref="DirectGrantToken"/> into the store, owned by
    /// <paramref name="tenantId"/>. The authorizer reads it back through its own tenant-pinned
    /// lookup, so the row's tenant is what the pin is tested against.
    /// </summary>
    private async Task<Guid> SeedDirectGrantAsync(
        Guid tenantId, Guid subjectId, DateTime? revokedAt = null, params string[] scopes)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync();
        db.TenantId = tenantId;

        var grant = new OAuthGrantEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            SubjectId = subjectId,
            GrantType = OAuthGrantTypes.Direct,
            TokenHash = HashUtils.Sha256Hex(DirectGrantToken),
            Scopes = [.. scopes],
            RevokedAt = revokedAt,
        };

        db.OAuthGrants.Add(grant);
        await db.SaveChangesAsync();

        return grant.Id;
    }

    /// <summary>
    /// Writes a grant carrying a token imported from a classic Nightscout instance. Such a token is
    /// matched by digest prefix rather than by hash, so it reaches the hub over the same path as a
    /// minted one but resolves through a different rule.
    /// </summary>
    private async Task SeedImportedNightscoutGrantAsync(
        Guid tenantId, Guid subjectId, params string[] scopes)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync();
        db.TenantId = tenantId;

        var grant = OAuthGrantEntity.AdoptedLegacyCredential(
            subjectId, "Imported token", scopes, legacyTokenDigest: LegacyDigest);
        grant.TenantId = tenantId;

        db.OAuthGrants.Add(grant);

        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Jwt_pinned_to_connection_tenant_with_required_scope_is_authorized()
    {
        SetupValidJwt(Tenant, Scope.GlucoseRead, Scope.DeviceNotify);
        var authorizer = CreateAuthorizer();

        var result = await authorizer.AuthorizeTokenAsync(
            JwtShapedToken, Tenant, Scope.GlucoseRead);

        result.Should().NotBeNull();
        result!.Kind.Should().Be(HubCredentialKind.Subject);
    }

    [Fact]
    public async Task Jwt_from_another_tenant_is_rejected()
    {
        SetupValidJwt(OtherTenant, Scope.GlucoseRead);
        var authorizer = CreateAuthorizer();

        var result = await authorizer.AuthorizeTokenAsync(
            JwtShapedToken, Tenant, Scope.GlucoseRead);

        result.Should().BeNull();
    }

    [Fact]
    public async Task Unpinned_jwt_is_rejected()
    {
        SetupValidJwt(tenantId: null, Scope.GlucoseRead);
        var authorizer = CreateAuthorizer();

        var result = await authorizer.AuthorizeTokenAsync(
            JwtShapedToken, Tenant, Scope.GlucoseRead);

        result.Should().BeNull();
    }

    [Fact]
    public async Task Jwt_without_required_scope_is_rejected()
    {
        SetupValidJwt(Tenant, Scope.TherapyRead);
        var authorizer = CreateAuthorizer();

        var result = await authorizer.AuthorizeTokenAsync(
            JwtShapedToken, Tenant, Scope.GlucoseRead);

        result.Should().BeNull();
    }

    [Fact]
    public async Task Jwt_whose_grant_is_revoked_is_rejected()
    {
        var grantId = Guid.CreateVersion7();
        SetupValidJwt(Tenant, grantId, Scope.GlucoseRead);
        _grantService
            .Setup(g => g.FindLiveGrantAsync(grantId, Tenant, It.IsAny<CancellationToken>()))
            .ReturnsAsync((OAuthGrantState?)null);
        var authorizer = CreateAuthorizer();

        var result = await authorizer.AuthorizeTokenAsync(
            JwtShapedToken, Tenant, Scope.GlucoseRead);

        result.Should().BeNull();
    }

    [Fact]
    public async Task Jwt_with_readwrite_scope_satisfies_read_requirement()
    {
        SetupValidJwt(Tenant, Scope.GlucoseReadWrite);
        var authorizer = CreateAuthorizer();

        var result = await authorizer.AuthorizeTokenAsync(
            JwtShapedToken, Tenant, Scope.GlucoseRead);

        result.Should().NotBeNull();
    }

    [Fact]
    public async Task Revoked_jwt_is_rejected()
    {
        SetupValidJwt(Tenant, Scope.GlucoseRead);
        _revocationCache.Setup(c => c.IsRevokedAsync("jti-1")).ReturnsAsync(true);
        var authorizer = CreateAuthorizer();

        var result = await authorizer.AuthorizeTokenAsync(
            JwtShapedToken, Tenant, Scope.GlucoseRead);

        result.Should().BeNull();
    }

    [Fact]
    public async Task Invalid_jwt_is_rejected()
    {
        _jwtService
            .Setup(s => s.ValidateAccessToken(JwtShapedToken))
            .Returns(JwtValidationResult.Failure("bad signature", JwtValidationError.InvalidSignature));
        var authorizer = CreateAuthorizer();

        var result = await authorizer.AuthorizeTokenAsync(
            JwtShapedToken, Tenant, Scope.GlucoseRead);

        result.Should().BeNull();
    }

    [Fact]
    public async Task Jwt_carrying_a_scope_the_membership_no_longer_grants_is_rejected()
    {
        // A token's scopes are frozen at issue; a membership is not. A member demoted to read-only
        // must lose alert acknowledgement on the hub the moment the demotion lands, exactly as
        // MemberScopeMiddleware makes them lose it over HTTP.
        SetupValidJwt(Tenant, Scope.AlertsReadWrite);
        SeedMember(Tenant, JwtSubject, Scope.GlucoseRead, Scope.AlertsRead);
        var authorizer = CreateAuthorizer();

        var result = await authorizer.AuthorizeTokenAsync(
            JwtShapedToken, Tenant, Scope.AlertsReadWrite);

        result.Should().BeNull();
    }

    [Fact]
    public async Task Jwt_carrying_its_own_24_hour_limit_is_clamped_even_for_an_owner()
    {
        // The owner's membership is exempt from its own flag, but a credential's limit is a ceiling
        // the holder chose for the token.
        SetupValidJwt(Tenant, grantId: null, limitTo24Hours: true, Scope.GlucoseRead);
        var authorizer = CreateAuthorizer();

        var result = await authorizer.AuthorizeTokenAsync(
            JwtShapedToken, Tenant, Scope.GlucoseRead);

        result.Should().NotBeNull();
        result!.HistoryClamped.Should().BeTrue();
    }

    [Fact]
    public async Task Unflagged_jwt_on_a_membership_limited_to_24_hours_is_clamped()
    {
        SetupValidJwt(Tenant, Scope.GlucoseRead);
        SeedMember(Tenant, JwtSubject, limitTo24Hours: true, Scope.GlucoseRead);
        var authorizer = CreateAuthorizer();

        var result = await authorizer.AuthorizeTokenAsync(
            JwtShapedToken, Tenant, Scope.GlucoseRead);

        result.Should().NotBeNull();
        result!.HistoryClamped.Should().BeTrue();
    }

    [Fact]
    public async Task Membership_limit_is_ignored_for_a_member_who_manages_site_settings()
    {
        SetupValidJwt(Tenant, Scope.GlucoseRead);
        SeedMember(Tenant, JwtSubject, limitTo24Hours: true, Scope.GlucoseRead, Scope.TenantSettings);
        var authorizer = CreateAuthorizer();

        var result = await authorizer.AuthorizeTokenAsync(
            JwtShapedToken, Tenant, Scope.GlucoseRead);

        result.Should().NotBeNull();
        result!.HistoryClamped.Should().BeFalse();
    }

    [Fact]
    public async Task Unflagged_jwt_on_an_unflagged_membership_reads_full_history()
    {
        SetupValidJwt(Tenant, Scope.GlucoseRead);
        SeedMember(Tenant, JwtSubject, Scope.GlucoseRead);
        var authorizer = CreateAuthorizer();

        var result = await authorizer.AuthorizeTokenAsync(
            JwtShapedToken, Tenant, Scope.GlucoseRead);

        result.Should().NotBeNull();
        result!.HistoryClamped.Should().BeFalse();
    }

    [Fact]
    public async Task Jwt_scopes_are_narrowed_to_what_the_membership_grants()
    {
        // The credential is the ceiling in the other direction too: the authorized connection must
        // not carry a scope the token holds but the membership does not, because the hub freezes
        // this scope set for the life of the connection.
        SetupValidJwt(Tenant, Scope.GlucoseRead, Scope.TreatmentsRead);
        SeedMember(Tenant, JwtSubject, Scope.GlucoseRead);
        var authorizer = CreateAuthorizer();

        var result = await authorizer.AuthorizeTokenAsync(
            JwtShapedToken, Tenant, Scope.GlucoseRead);

        result.Should().NotBeNull();
        result!.Satisfies(Scope.TreatmentsRead).Should().BeFalse();
    }

    [Fact]
    public async Task Jwt_for_a_subject_with_no_membership_on_the_connection_tenant_is_rejected()
    {
        // AuthenticationMiddleware rejects a membership-less OAuth access token outright over HTTP;
        // the hub must not be the one plane where it still authorizes.
        SetupValidJwt(Tenant, Scope.GlucoseRead);
        SeedMember(OtherTenant, JwtSubject, Scope.GlucoseRead);
        var authorizer = CreateAuthorizer();

        var result = await authorizer.AuthorizeTokenAsync(
            JwtShapedToken, Tenant, Scope.GlucoseRead);

        result.Should().BeNull();
    }

    [Fact]
    public async Task Jwt_with_null_connection_tenant_is_rejected()
    {
        SetupValidJwt(Tenant, Scope.GlucoseRead);
        var authorizer = CreateAuthorizer();

        var result = await authorizer.AuthorizeTokenAsync(
            JwtShapedToken, connectionTenantId: null, Scope.GlucoseRead);

        result.Should().BeNull();
    }

    [Fact]
    public async Task Imported_Nightscout_token_for_a_member_of_the_connection_tenant_is_authorized()
    {
        var subjectId = Guid.CreateVersion7();
        await SeedImportedNightscoutGrantAsync(Tenant, subjectId, Scope.GlucoseRead);
        SeedMember(Tenant, subjectId, Scope.GlucoseRead);
        var authorizer = CreateAuthorizer();

        var result = await authorizer.AuthorizeTokenAsync(
            LegacyToken, Tenant, Scope.GlucoseRead);

        result.Should().NotBeNull();
        result!.TenantId.Should().Be(Tenant);
    }

    [Fact]
    public async Task Imported_Nightscout_token_from_another_tenants_grant_is_rejected()
    {
        // The lookup is pinned to the connection's tenant, so a token imported into another tenant
        // cannot reach this one's groups even when its subject is a member of both.
        var subjectId = Guid.CreateVersion7();
        await SeedImportedNightscoutGrantAsync(OtherTenant, subjectId, Scope.GlucoseRead);
        SeedMember(Tenant, subjectId, Scope.GlucoseRead);
        var authorizer = CreateAuthorizer();

        var result = await authorizer.AuthorizeTokenAsync(
            LegacyToken, Tenant, Scope.GlucoseRead);

        result.Should().BeNull();
    }

    [Fact]
    public async Task Imported_Nightscout_token_whose_subject_is_not_a_member_is_rejected()
    {
        // The grant proves the credential exists; membership is what admits it to the tenant.
        var subjectId = Guid.CreateVersion7();
        await SeedImportedNightscoutGrantAsync(Tenant, subjectId, Scope.GlucoseRead);
        SeedMember(OtherTenant, subjectId, Scope.GlucoseRead);
        var authorizer = CreateAuthorizer();

        var result = await authorizer.AuthorizeTokenAsync(
            LegacyToken, Tenant, Scope.GlucoseRead);

        result.Should().BeNull();
    }

    [Fact]
    public async Task Imported_Nightscout_token_without_the_required_scope_is_rejected()
    {
        var subjectId = Guid.CreateVersion7();
        // The grant carries only therapy, so the glucose gate is not satisfied.
        await SeedImportedNightscoutGrantAsync(Tenant, subjectId, Scope.TherapyRead);
        SeedMember(Tenant, subjectId, Scope.GlucoseRead, Scope.TherapyRead);
        var authorizer = CreateAuthorizer();

        var result = await authorizer.AuthorizeTokenAsync(
            LegacyToken, Tenant, Scope.GlucoseRead);

        result.Should().BeNull();
    }

    [Fact]
    public async Task Direct_grant_token_pinned_to_another_tenant_is_rejected()
    {
        // The grant exists and its subject is a member of the connection's tenant; only the grant
        // row's own tenant differs. The lookup is pinned to the connection's tenant, so it finds
        // nothing — a hub connection cannot reach another tenant's grant.
        var subjectId = Guid.CreateVersion7();
        await SeedDirectGrantAsync(OtherTenant, subjectId, revokedAt: null, Scope.GlucoseRead);
        SeedMember(Tenant, subjectId, Scope.GlucoseRead);
        var authorizer = CreateAuthorizer();

        var result = await authorizer.AuthorizeTokenAsync(
            DirectGrantToken, Tenant, Scope.GlucoseRead);

        result.Should().BeNull();
        _memberService.Verify(
            m => m.GetMemberAccessAsync(
                It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task Direct_grant_token_pinned_to_the_connection_tenant_is_authorized()
    {
        var subjectId = Guid.CreateVersion7();
        await SeedDirectGrantAsync(Tenant, subjectId, revokedAt: null, Scope.GlucoseRead);
        SeedMember(Tenant, subjectId, Scope.GlucoseRead);
        var authorizer = CreateAuthorizer();

        var result = await authorizer.AuthorizeTokenAsync(
            DirectGrantToken, Tenant, Scope.GlucoseRead);

        result.Should().NotBeNull();
        result!.TenantId.Should().Be(Tenant);
        result.Kind.Should().Be(HubCredentialKind.Subject);
        result.SubjectId.Should().Be(subjectId);
    }

    [Fact]
    public async Task Direct_grant_limited_to_24_hours_is_clamped()
    {
        var subjectId = Guid.CreateVersion7();
        var grantId = await SeedDirectGrantAsync(Tenant, subjectId, revokedAt: null, Scope.GlucoseRead);
        await LimitDirectGrantTo24HoursAsync(grantId);
        SeedMember(Tenant, subjectId, Scope.GlucoseRead);
        var authorizer = CreateAuthorizer();

        var result = await authorizer.AuthorizeTokenAsync(
            DirectGrantToken, Tenant, Scope.GlucoseRead);

        result.Should().NotBeNull();
        result!.HistoryClamped.Should().BeTrue();
    }

    [Fact]
    public async Task Unflagged_direct_grant_on_a_membership_limited_to_24_hours_is_clamped()
    {
        var subjectId = Guid.CreateVersion7();
        await SeedDirectGrantAsync(Tenant, subjectId, revokedAt: null, Scope.GlucoseRead);
        SeedMember(Tenant, subjectId, limitTo24Hours: true, Scope.GlucoseRead);
        var authorizer = CreateAuthorizer();

        var result = await authorizer.AuthorizeTokenAsync(
            DirectGrantToken, Tenant, Scope.GlucoseRead);

        result.Should().NotBeNull();
        result!.HistoryClamped.Should().BeTrue();
    }

    [Fact]
    public async Task Direct_grant_scopes_are_narrowed_to_what_the_membership_grants()
    {
        // A direct grant is a scoped credential, so membership is the other half of the ceiling
        // exactly as MemberScopeMiddleware applies it to the same credential over HTTP.
        var subjectId = Guid.CreateVersion7();
        await SeedDirectGrantAsync(
            Tenant, subjectId, revokedAt: null, Scope.GlucoseRead, Scope.TreatmentsRead);
        SeedMember(Tenant, subjectId, Scope.GlucoseRead);
        var authorizer = CreateAuthorizer();

        var result = await authorizer.AuthorizeTokenAsync(
            DirectGrantToken, Tenant, Scope.GlucoseRead);

        result.Should().NotBeNull();
        result!.Satisfies(Scope.TreatmentsRead).Should().BeFalse();
    }

    [Fact]
    public async Task Direct_grant_whose_subject_is_not_a_member_is_rejected()
    {
        var subjectId = Guid.CreateVersion7();
        await SeedDirectGrantAsync(Tenant, subjectId, revokedAt: null, Scope.GlucoseRead);
        SeedMember(OtherTenant, subjectId, Scope.GlucoseRead);
        var authorizer = CreateAuthorizer();

        var result = await authorizer.AuthorizeTokenAsync(
            DirectGrantToken, Tenant, Scope.GlucoseRead);

        result.Should().BeNull();
    }

    [Fact]
    public async Task Revoked_direct_grant_is_rejected()
    {
        var subjectId = Guid.CreateVersion7();
        await SeedDirectGrantAsync(
            Tenant, subjectId, DateTime.UtcNow.AddMinutes(-1), Scope.GlucoseRead);
        SeedMember(Tenant, subjectId, Scope.GlucoseRead);
        var authorizer = CreateAuthorizer();

        var result = await authorizer.AuthorizeTokenAsync(
            DirectGrantToken, Tenant, Scope.GlucoseRead);

        result.Should().BeNull();
    }

    [Fact]
    public async Task Unknown_direct_grant_token_is_rejected()
    {
        var authorizer = CreateAuthorizer();

        var result = await authorizer.AuthorizeTokenAsync(
            DirectGrantToken, Tenant, Scope.GlucoseRead);

        result.Should().BeNull();
    }

    [Fact]
    public async Task Unknown_legacy_token_is_rejected()
    {
        // Nothing seeded: a name-hash token matching no grant authorizes nothing.
        var authorizer = CreateAuthorizer();

        var result = await authorizer.AuthorizeTokenAsync(
            LegacyToken, Tenant, Scope.GlucoseRead);

        result.Should().BeNull();
    }

    [Fact]
    public void Instance_key_is_authorized_only_when_the_hash_matches()
    {
        var authorizer = CreateAuthorizer(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["INSTANCE_KEY"] = "s3cret" })
            .Build());

        var expected = HashUtils.Sha256Hex("s3cret");

        var granted = authorizer.AuthorizeInstanceKey(expected, Tenant);
        granted.Should().NotBeNull();
        granted!.Scopes.Should().Contain(Scope.FullAccess);
        granted.Kind.Should().Be(HubCredentialKind.Infrastructure);

        authorizer.AuthorizeInstanceKey("deadbeef", Tenant).Should().BeNull();
        authorizer.AuthorizeInstanceKey(expected, connectionTenantId: null).Should().BeNull();
    }

    [Fact]
    public void Instance_key_is_rejected_when_none_is_configured()
    {
        var authorizer = CreateAuthorizer();

        authorizer.AuthorizeInstanceKey(HashUtils.Sha256Hex(""), Tenant).Should().BeNull();
    }
}
