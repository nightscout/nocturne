using Microsoft.Extensions.Time.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Hubs;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Identity;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Hubs;

/// <summary>
/// A hub credential is proven again from the records that keep it valid, never from the lifetime of
/// the access token it was presented with: a live grant keeps an expired token's connection, while
/// a revoked or expired grant, a removed or narrowed membership, a new history clamp, a deactivated
/// subject or a logged-out session withdraws it.
/// </summary>
[Trait("Category", "Unit")]
public class HubCredentialVerifierTests
{
    private static readonly Guid Tenant = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly TenantContext TenantContext = new(Tenant, "default", "Default", IsActive: true, IsDemo: false);

    private readonly IDbContextFactory<NocturneDbContext> _contexts =
        TestDbContextFactory.ForInMemoryDatabase($"hub_verifier_{Guid.NewGuid()}", Tenant);

    private readonly Guid _subject = Guid.NewGuid();
    private readonly Guid _grant = Guid.NewGuid();
    private readonly Mock<ITenantMemberService> _members = new();
    private readonly Mock<IGuestLinkService> _guestLinks = new();
    private readonly Mock<ITenantOverviewService> _overview = new();
    private readonly Mock<IOAuthTokenRevocationCache> _revokedTokens = new();

    private static readonly IReadOnlySet<string> MemberPermissions =
        new HashSet<string> { Scope.GlucoseRead, Scope.AlertsRead };

    public HubCredentialVerifierTests()
    {
        Member(MemberPermissions, limitTo24Hours: false);
    }

    private void Member(IReadOnlySet<string>? permissions, bool limitTo24Hours) =>
        _members
            .Setup(m => m.GetMemberAccessAsync(_subject, Tenant, It.IsAny<CancellationToken>()))
            .ReturnsAsync(permissions is null ? null : new TenantMemberAccess(permissions, limitTo24Hours, null));

    private async Task SeedAsync(
        bool subjectActive = true,
        bool platformAdmin = false,
        DateTime? grantRevokedAt = null,
        DateTime? grantExpiresAt = null,
        params string?[] sessions)
    {
        await using var db = await _contexts.CreateDbContextAsync();
        db.Tenants.Add(new TenantEntity { Id = Tenant, Slug = "default", DisplayName = "Default", IsActive = true });
        db.Subjects.Add(new SubjectEntity
        {
            Id = _subject, Name = "Member", IsActive = subjectActive, IsPlatformAdmin = platformAdmin,
        });
        db.OAuthGrants.Add(new OAuthGrantEntity
        {
            Id = _grant,
            TenantId = Tenant,
            SubjectId = _subject,
            GrantType = OAuthGrantTypes.Direct,
            Scopes = [Scope.GlucoseRead, Scope.AlertsRead],
            RevokedAt = grantRevokedAt,
            ExpiresAt = grantExpiresAt,
        });
        foreach (var session in sessions)
        {
            db.RefreshTokens.Add(new RefreshTokenEntity
            {
                Id = Guid.NewGuid(), SubjectId = _subject, OidcSessionId = session, TokenHash = $"hash-{session}",
                ExpiresAt = DateTime.UtcNow.AddDays(1),
            });
        }
        await db.SaveChangesAsync();
    }

    private Task SignOutAsync(string session) =>
        UpdateAsync(db => db.RefreshTokens.Single(t => t.OidcSessionId == session).RevokedAt = DateTime.UtcNow);

    private async Task UpdateAsync(Action<NocturneDbContext> change)
    {
        await using var db = await _contexts.CreateDbContextAsync();
        change(db);
        await db.SaveChangesAsync();
    }

    private HubCredentialVerifier Verifier() => new(VerifierServices(_members.Object), TimeProvider.System);

    private ServiceProvider VerifierServices(ITenantMemberService members) =>
        new ServiceCollection()
            .AddSingleton(_contexts.AsNocturneFactory())
            .AddSingleton<ISubjectRepository>(new SubjectRepository(_contexts.AsNocturneFactory(), AccountLinkRoutes.Off, time: TimeProvider.System))
            .AddSingleton<ITenantRepository>(new TenantRepository(_contexts.AsNocturneFactory()))
            .AddSingleton<IOAuthGrantRepository>(new OAuthGrantRepository(_contexts.AsNocturneFactory()))
            .AddSingleton<IFirstPartyTokenRepository>(new EfFirstPartyTokenRepository(_contexts.AsNocturneFactory()))
            .AddSingleton(members)
            .AddSingleton(_guestLinks.Object)
            .AddSingleton(_overview.Object)
            .AddSingleton(_revokedTokens.Object)
            .AddScoped<ITenantAccessor, HttpContextTenantAccessor>()
            .BuildServiceProvider();

    private HubAuthorization Credential(
        AuthType authType, Guid? grantId, HubCredentialKind kind = HubCredentialKind.Subject, TimeSpan? expiresIn = null,
        string? sessionId = null) =>
        new(Tenant, new HashSet<string>(), kind, authType is AuthType.Guest ? null : _subject, HistoryClamped: false)
        {
            Source = new HubCredentialSource(
                authType,
                authType is AuthType.Guest ? null : _subject,
                grantId,
                Scope.Normalize([Scope.GlucoseRead, Scope.AlertsRead]),
                LimitTo24Hours: false,
                ExpiresAt: DateTimeOffset.UtcNow + (expiresIn ?? TimeSpan.FromMinutes(-30)),
                sessionId),
        };

    /// <summary>The credential as the connection was admitted with it, proven from the seeded state.</summary>
    private async Task<HubAuthorization> AdmittedAsync(HubAuthorization credential)
    {
        var admitted = await Verifier().ProveAsync(credential, TenantContext);
        admitted.Should().NotBeNull();
        admitted!.Scopes.Should().NotBeEmpty();
        return admitted;
    }

    private async Task<bool> StillCoveredAsync(HubAuthorization admitted) =>
        admitted.IsCoveredBy(await Verifier().ProveAsync(admitted, TenantContext));

    [Theory]
    [InlineData(AuthType.OAuthAccessToken)]
    [InlineData(AuthType.DirectGrant)]
    [InlineData(AuthType.ApiKey)]
    public async Task A_live_grant_keeps_a_credential_whose_access_token_has_expired(AuthType authType)
    {
        await SeedAsync();
        var admitted = await AdmittedAsync(Credential(authType, _grant));

        (await StillCoveredAsync(admitted)).Should().BeTrue();
    }

    [Theory]
    [InlineData(AuthType.OAuthAccessToken)]
    [InlineData(AuthType.DirectGrant)]
    [InlineData(AuthType.ApiKey)]
    public async Task A_revoked_grant_withdraws_the_credential(AuthType authType)
    {
        await SeedAsync();
        var admitted = await AdmittedAsync(Credential(authType, _grant));

        await UpdateAsync(db => db.OAuthGrants.Single().RevokedAt = DateTime.UtcNow);

        (await StillCoveredAsync(admitted)).Should().BeFalse();
    }

    [Theory]
    [InlineData(AuthType.DirectGrant)]
    [InlineData(AuthType.ApiKey)]
    public async Task An_expired_grant_withdraws_the_credential(AuthType authType)
    {
        await SeedAsync();
        var admitted = await AdmittedAsync(Credential(authType, _grant));

        await UpdateAsync(db => db.OAuthGrants.Single().ExpiresAt = DateTime.UtcNow.AddMinutes(-1));

        (await StillCoveredAsync(admitted)).Should().BeFalse();
    }

    [Theory]
    [InlineData(AuthType.OAuthAccessToken)]
    [InlineData(AuthType.DirectGrant)]
    [InlineData(AuthType.LegacyJwt)]
    public async Task A_removed_member_loses_the_credential(AuthType authType)
    {
        await SeedAsync(sessions: "laptop");
        var admitted = await AdmittedAsync(
            Credential(authType, authType is AuthType.LegacyJwt ? null : _grant, expiresIn: TimeSpan.FromMinutes(5),
                sessionId: authType is AuthType.LegacyJwt ? "laptop" : null));

        Member(null, limitTo24Hours: false);

        (await StillCoveredAsync(admitted)).Should().BeFalse();
    }

    [Theory]
    [InlineData(AuthType.OAuthAccessToken)]
    public async Task A_token_with_no_grant_behind_it_lasts_only_as_long_as_the_token(AuthType authType)
    {
        await SeedAsync();
        var live = Credential(authType, null, expiresIn: TimeSpan.FromMinutes(5));
        var admitted = await AdmittedAsync(live);
        (await StillCoveredAsync(admitted)).Should().BeTrue();

        var lapsed = admitted with { Source = admitted.Source! with { ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1) } };

        (await Verifier().ProveAsync(lapsed, TenantContext)).Should().BeNull();
    }

    [Theory]
    [InlineData(AuthType.OAuthAccessToken)]
    public async Task A_token_minted_from_a_grant_ends_when_the_grant_is_revoked_or_expires(AuthType authType)
    {
        await SeedAsync();
        var admitted = await AdmittedAsync(Credential(authType, _grant));

        await UpdateAsync(db => db.OAuthGrants.Single().ExpiresAt = DateTime.UtcNow.AddMinutes(-1));
        (await StillCoveredAsync(admitted)).Should().BeFalse();

        await UpdateAsync(db =>
        {
            var grant = db.OAuthGrants.Single();
            grant.ExpiresAt = null;
            grant.RevokedAt = DateTime.UtcNow;
        });
        (await StillCoveredAsync(admitted)).Should().BeFalse();
    }

    [Theory]
    [InlineData(AuthType.OAuthAccessToken)]
    [InlineData(AuthType.DirectGrant)]
    [InlineData(AuthType.ApiKey)]
    public async Task A_narrowed_or_newly_limited_grant_withdraws_the_credential(AuthType authType)
    {
        await SeedAsync();
        var admitted = await AdmittedAsync(Credential(authType, _grant));

        await UpdateAsync(db => db.OAuthGrants.Single().Scopes = [Scope.AlertsRead]);
        (await Verifier().ProveAsync(admitted, TenantContext))!.Scopes.Should().BeEquivalentTo([Scope.AlertsRead]);
        (await StillCoveredAsync(admitted)).Should().BeFalse();

        await UpdateAsync(db =>
        {
            var grant = db.OAuthGrants.Single();
            grant.Scopes = [Scope.GlucoseRead, Scope.AlertsRead];
            grant.LimitTo24Hours = true;
        });
        (await StillCoveredAsync(admitted)).Should().BeFalse();
    }

    [Fact]
    public async Task A_widened_grant_adds_nothing_to_a_token_minted_before()
    {
        await SeedAsync();
        await UpdateAsync(db => db.OAuthGrants.Single().Scopes = [Scope.GlucoseReadWrite, Scope.AlertsRead, Scope.TreatmentsRead]);

        var admitted = await AdmittedAsync(Credential(AuthType.OAuthAccessToken, _grant));

        admitted.Scopes.Should().BeEquivalentTo([Scope.GlucoseRead, Scope.AlertsRead]);
    }

    [Fact]
    public async Task An_api_secret_is_held_to_its_subjects_membership()
    {
        await SeedAsync();
        var admitted = await AdmittedAsync(Credential(AuthType.ApiKey, _grant));
        (await StillCoveredAsync(admitted)).Should().BeTrue();

        Member(null, limitTo24Hours: false);

        (await Verifier().ProveAsync(admitted, TenantContext)).Should().BeNull(
            "over HTTP an api-secret whose subject holds no membership authenticates as no one");
    }

    [Theory]
    [InlineData(AuthType.ApiKey)]
    [InlineData(AuthType.DirectGrant)]
    [InlineData(AuthType.OAuthAccessToken)]
    [InlineData(AuthType.SessionCookie)]
    public async Task A_membership_whose_end_passes_withdraws_the_credential_until_the_end_moves_later(AuthType authType)
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 22, 9, 0, 0, TimeSpan.Zero));
        await SeedAsync(sessions: ["laptop"]);
        await using (var db = await _contexts.CreateDbContextAsync())
        {
            db.TenantMembers.Add(new TenantMemberEntity
            {
                Id = Guid.NewGuid(),
                TenantId = Tenant,
                SubjectId = _subject,
                DirectPermissions = [.. MemberPermissions],
                AccessEndsAt = clock.GetUtcNow().UtcDateTime.AddMinutes(1),
            });
            await db.SaveChangesAsync();
        }

        var members = new TenantMemberService(new TenantMembershipRepository(_contexts.AsNocturneFactory(), AccountLinkRoutes.Off), clock);
        HubCredentialVerifier Verify() => new(VerifierServices(members), clock);
        var credential = Credential(
            authType,
            authType is AuthType.SessionCookie ? null : _grant,
            expiresIn: TimeSpan.FromMinutes(30),
            sessionId: authType is AuthType.SessionCookie ? "laptop" : null);

        var admitted = await Verify().ProveAsync(credential, TenantContext);
        admitted.Should().NotBeNull();

        clock.Advance(TimeSpan.FromMinutes(1));
        (await Verify().ProveAsync(admitted!, TenantContext)).Should().BeNull("the end instant itself has ended");

        await UpdateAsync(db => db.TenantMembers.Single().AccessEndsAt = clock.GetUtcNow().UtcDateTime.AddDays(1));
        admitted!.IsCoveredBy(await Verify().ProveAsync(admitted, TenantContext)).Should().BeTrue(
            "nothing was revoked, so a later end restores the same access");
    }

    [Fact]
    public async Task A_narrowed_membership_withdraws_the_credential()
    {
        await SeedAsync();
        var admitted = await AdmittedAsync(Credential(AuthType.OAuthAccessToken, _grant));

        Member(new HashSet<string> { Scope.GlucoseRead }, limitTo24Hours: false);

        (await StillCoveredAsync(admitted)).Should().BeFalse();
    }

    [Fact]
    public async Task A_new_history_clamp_withdraws_the_credential()
    {
        await SeedAsync();
        var admitted = await AdmittedAsync(Credential(AuthType.OAuthAccessToken, _grant));

        Member(MemberPermissions, limitTo24Hours: true);

        (await StillCoveredAsync(admitted)).Should().BeFalse();
    }

    [Fact]
    public async Task A_deactivated_subject_loses_the_credential()
    {
        await SeedAsync();
        var admitted = await AdmittedAsync(Credential(AuthType.OAuthAccessToken, _grant));

        await UpdateAsync(db => db.Subjects.Single().IsActive = false);

        (await StillCoveredAsync(admitted)).Should().BeFalse();
    }

    [Theory]
    [InlineData(AuthType.SessionCookie)]
    [InlineData(AuthType.LegacyJwt)]
    [InlineData(AuthType.RemoteSession)]
    public async Task A_session_login_lasts_while_the_subject_has_a_session(AuthType authType)
    {
        await SeedAsync(sessions: "laptop");
        var admitted = await AdmittedAsync(Credential(authType, null, sessionId: "laptop"));
        (await StillCoveredAsync(admitted)).Should().BeTrue();

        await SignOutAsync("laptop");

        (await StillCoveredAsync(admitted)).Should().BeFalse();
    }

    [Fact]
    public async Task Signing_out_one_session_ends_only_that_sessions_login()
    {
        await SeedAsync(sessions: ["laptop", "phone"]);
        var laptop = await AdmittedAsync(Credential(AuthType.SessionCookie, null, sessionId: "laptop"));
        var phone = await AdmittedAsync(Credential(AuthType.SessionCookie, null, sessionId: "phone"));

        await SignOutAsync("laptop");

        (await StillCoveredAsync(laptop)).Should().BeFalse();
        (await StillCoveredAsync(phone)).Should().BeTrue();
    }

    [Fact]
    public async Task A_legacy_session_login_lasts_while_its_untagged_token_is_live()
    {
        await SeedAsync(sessions: "phone");
        var legacyToken = Guid.NewGuid();
        await UpdateAsync(db => db.RefreshTokens.Add(new RefreshTokenEntity
        {
            Id = legacyToken, SubjectId = _subject, OidcSessionId = null, TokenHash = "hash-legacy",
            ExpiresAt = DateTime.UtcNow.AddDays(1),
        }));
        var admitted = await AdmittedAsync(
            Credential(AuthType.SessionCookie, null, sessionId: legacyToken.ToString()));
        (await StillCoveredAsync(admitted)).Should().BeTrue();

        await UpdateAsync(db => db.RefreshTokens.Single(t => t.Id == legacyToken).RevokedAt = DateTime.UtcNow);

        (await StillCoveredAsync(admitted)).Should().BeFalse();
    }

    [Theory]
    [InlineData(AuthType.SessionCookie)]
    [InlineData(AuthType.LegacyJwt)]
    [InlineData(AuthType.RemoteSession)]
    public async Task A_session_login_without_its_session_id_is_not_live_whatever_sessions_the_subject_has(AuthType authType)
    {
        await SeedAsync(sessions: ["laptop", "phone"]);

        var admitted = await Verifier().ProveAsync(
            Credential(authType, null, expiresIn: TimeSpan.FromMinutes(30)), TenantContext);

        admitted.Should().BeNull("a session token that names no session is not live over HTTP");
    }

    [Theory]
    [InlineData(AuthType.SessionCookie)]
    [InlineData(AuthType.LegacyJwt)]
    [InlineData(AuthType.RemoteSession)]
    public async Task A_session_login_of_any_session_type_ends_with_its_session_though_its_token_has_time_left(AuthType authType)
    {
        await SeedAsync(sessions: ["laptop", "phone"]);
        var laptop = Credential(authType, null, expiresIn: TimeSpan.FromMinutes(30), sessionId: "laptop");
        var phone = Credential(authType, null, expiresIn: TimeSpan.FromMinutes(30), sessionId: "phone");
        var admittedLaptop = await AdmittedAsync(laptop);
        var admittedPhone = await AdmittedAsync(phone);

        await SignOutAsync("laptop");

        (await StillCoveredAsync(admittedLaptop)).Should().BeFalse();
        (await StillCoveredAsync(admittedPhone)).Should().BeTrue();
    }

    [Theory]
    [InlineData(AuthType.SessionCookie)]
    [InlineData(AuthType.LegacyJwt)]
    public async Task An_overview_connection_of_any_session_type_ends_with_its_session(AuthType authType)
    {
        await SeedAsync(sessions: ["laptop", "phone"]);
        Reaches(Tenant);
        var laptop = Overview(Tenant) with { AuthType = authType, SessionId = "laptop" };
        var phone = laptop with { SessionId = "phone" };

        await SignOutAsync("laptop");

        (await Verifier().StillHoldsAsync(laptop)).Should().BeFalse();
        (await Verifier().StillHoldsAsync(phone)).Should().BeTrue();
    }

    [Theory]
    [InlineData(AuthType.SessionCookie)]
    [InlineData(AuthType.LegacyJwt)]
    public async Task An_overview_connection_without_its_session_id_does_not_hold(AuthType authType)
    {
        await SeedAsync(sessions: ["laptop"]);
        Reaches(Tenant);

        (await Verifier().StillHoldsAsync(Overview(Tenant) with { AuthType = authType, SessionId = null }))
            .Should().BeFalse();
    }

    [Fact]
    public async Task A_guest_credential_lasts_while_its_guest_link_does()
    {
        await SeedAsync();
        _guestLinks
            .Setup(g => g.ValidateSessionAsync(_grant, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GuestSessionInfo(_grant, Tenant, _subject, [Scope.GlucoseRead], "Link", DateTime.UtcNow.AddDays(1)));
        var admitted = await AdmittedAsync(Credential(AuthType.Guest, _grant, HubCredentialKind.Restricted));
        (await StillCoveredAsync(admitted)).Should().BeTrue();

        _guestLinks
            .Setup(g => g.ValidateSessionAsync(_grant, It.IsAny<CancellationToken>()))
            .ReturnsAsync((GuestSessionInfo?)null);

        (await StillCoveredAsync(admitted)).Should().BeFalse();
    }

    /// <summary>A guest link made, activated and admitted on the real guest link service, which the hub proves it against.</summary>
    private async Task<(GuestLinkService Links, INocturneDbContextFactory Contexts, HubAuthorization Admitted)> AdmittedGuestAsync()
    {
        await SeedAsync();
        var contexts = _contexts.AsNocturneFactory();
        var sessions = new GuestSessionCacheService(new MemoryCache(new MemoryCacheOptions()));
        var links = new GuestLinkService(
            contexts, new OAuthGrantRepository(contexts), new LinkMaker().Members, sessions, new GrantRevocationService(sessions, new MemoryCache(new MemoryCacheOptions())),
            TimeProvider.System,
            NullLogger<GuestLinkService>.Instance);
        _guestLinks
            .Setup(g => g.ValidateSessionAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns((Guid id, CancellationToken ct) => links.ValidateSessionAsync(id, ct));
        var created = await links.CreateGuestLinkAsync(
            _subject, new CredentialMaker(_subject, null, ReadAsMember: false), "Link", "https://example.test",
            new HashSet<string> { Scope.FullAccess });
        (await links.ActivateAsync(created.Code, null, null)).Success.Should().BeTrue();

        var admitted = await AdmittedAsync(Credential(AuthType.Guest, created.Info.Id, HubCredentialKind.Restricted));
        (await StillCoveredAsync(admitted)).Should().BeTrue();
        return (links, contexts, admitted);
    }

    [Fact]
    public async Task A_guest_credential_ends_when_its_link_is_capped_to_an_instant_that_has_passed()
    {
        var (_, contexts, admitted) = await AdmittedGuestAsync();

        await using (var unit = await DbUnitOfWork.OpenForTenantAsync(contexts, Tenant))
        {
            var capped = await new OAuthGrantRepository(unit).CapGrantsCreatedByAsync(
                _subject, DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow, CancellationToken.None);
            capped.Should().ContainSingle();
            await unit.Context.SaveChangesAsync();
        }

        (await StillCoveredAsync(admitted)).Should().BeFalse();
    }

    [Fact]
    public async Task A_guest_credential_ends_when_its_link_is_revoked_with_the_member_who_made_it()
    {
        var (_, contexts, admitted) = await AdmittedGuestAsync();

        await using (var unit = await DbUnitOfWork.OpenForTenantAsync(contexts, Tenant))
        {
            var grants = new OAuthGrantRepository(unit);
            var handedOut = await grants.GetLiveGuestLinksCreatedByAsync(_subject, DateTime.UtcNow, CancellationToken.None);
            await new GrantRevocationService(new GuestSessionCacheService(new MemoryCache(new MemoryCacheOptions())), new MemoryCache(new MemoryCacheOptions()))
                .StageAsync(unit, handedOut, DateTime.UtcNow, CancellationToken.None);
            await unit.Context.SaveChangesAsync();
        }

        (await StillCoveredAsync(admitted)).Should().BeFalse();
    }

    [Fact]
    public async Task Platform_access_lasts_while_the_subject_is_a_platform_admin()
    {
        await SeedAsync(platformAdmin: true, sessions: "operator");
        var credential = Credential(AuthType.PlatformAccess, null, sessionId: "operator") with
        {
            Scopes = new HashSet<string> { Scope.FullAccess },
            Source = Credential(AuthType.PlatformAccess, null, sessionId: "operator").Source! with { ExpiresAt = DateTimeOffset.UtcNow.AddHours(1) },
        };
        (await StillCoveredAsync(credential)).Should().BeTrue();

        await UpdateAsync(db => db.Subjects.Single().IsPlatformAdmin = false);

        (await StillCoveredAsync(credential)).Should().BeFalse();
    }

    [Fact]
    public async Task Platform_access_ends_when_its_token_is_revoked()
    {
        await SeedAsync(platformAdmin: true, sessions: "operator");
        var jti = Guid.NewGuid();
        var credential = Credential(AuthType.PlatformAccess, jti, sessionId: "operator") with
        {
            Scopes = new HashSet<string> { Scope.FullAccess },
            Source = Credential(AuthType.PlatformAccess, jti, sessionId: "operator").Source! with { ExpiresAt = DateTimeOffset.UtcNow.AddHours(1) },
        };
        (await StillCoveredAsync(credential)).Should().BeTrue();

        _revokedTokens.Setup(r => r.IsRevokedAsync(jti.ToString(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

        (await StillCoveredAsync(credential)).Should().BeFalse();
    }

    [Fact]
    public async Task Platform_access_ends_with_the_session_it_was_asked_for_with()
    {
        await SeedAsync(platformAdmin: true, sessions: "operator");
        var credential = Credential(AuthType.PlatformAccess, null, expiresIn: TimeSpan.FromHours(1), sessionId: "operator") with
        {
            Scopes = new HashSet<string> { Scope.FullAccess },
        };
        (await StillCoveredAsync(credential)).Should().BeTrue();

        await SignOutAsync("operator");

        (await StillCoveredAsync(credential)).Should().BeFalse();
    }

    private HubAuthorization InstanceKeyCredential() =>
        new(Tenant, new HashSet<string> { Scope.FullAccess }, HubCredentialKind.Subject, null, HistoryClamped: false)
        {
            Source = new HubCredentialSource(
                AuthType.InstanceKey, null, null, new HashSet<string> { Scope.FullAccess }, false, null),
        };

    public static TheoryData<string> TenantRemovals => new() { "deactivated", "deleted" };

    [Theory]
    [MemberData(nameof(TenantRemovals))]
    public async Task A_tenant_that_is_deactivated_or_deleted_withdraws_every_credential_on_it(string removal)
    {
        await SeedAsync();
        var member = await AdmittedAsync(Credential(AuthType.OAuthAccessToken, _grant));
        var instanceKey = await AdmittedAsync(InstanceKeyCredential());

        await UpdateAsync(db =>
        {
            var tenant = db.Tenants.Single();
            if (removal == "deleted") db.Tenants.Remove(tenant);
            else tenant.IsActive = false;
        });

        (await StillCoveredAsync(member)).Should().BeFalse();
        (await StillCoveredAsync(instanceKey)).Should().BeFalse();
    }

    [Fact]
    public async Task A_credential_with_no_source_cannot_be_proven()
    {
        var credential = new HubAuthorization(
            Tenant, new HashSet<string> { Scope.GlucoseRead }, HubCredentialKind.Subject, _subject, HistoryClamped: false);

        (await Verifier().ProveAsync(credential, TenantContext)).Should().BeNull();
    }

    private OverviewGrant Overview(params Guid[] tenants) => new(_subject, AuthType.LegacyJwt, tenants, "laptop");

    private void Reaches(params Guid[] tenants) =>
        _overview
            .Setup(o => o.GetGlucoseReadTenantsAsync(_subject, It.IsAny<CancellationToken>()))
            .ReturnsAsync(tenants
                .Select(id => new GlucoseReadTenant(
                    new TenantRecord(Id: id, Slug: "default", DisplayName: "Default", IsActive: true, IsDemo: false, AllowAccessRequests: true, AllowPublicDocs: false,
                OnboardingCompletedAt: null, SetupHubEnrolledAt: null, SetupStripDismissedRevision: null, PatientRelationship: null, HandedOverAt: null,
                DefaultGlucoseUnits: null, LastReadingAt: null, ShareTokenHash: null, ShareTokenEncrypted: null, ShareTokenSetAt: null,
                ShareLastAccessedAt: null, SysCreatedAt: DateTime.UtcNow, SysUpdatedAt: DateTime.UtcNow, DemoConfig: null),
                    new HashSet<string>(), false, new HashSet<string>()))
                .ToList());

    [Fact]
    public async Task An_overview_connection_lasts_while_it_reaches_every_tenant_it_receives()
    {
        await SeedAsync(sessions: "laptop");
        var other = Guid.NewGuid();
        Reaches(Tenant, other);
        (await Verifier().StillHoldsAsync(Overview(Tenant, other))).Should().BeTrue();

        Reaches(Tenant);
        (await Verifier().StillHoldsAsync(Overview(Tenant, other))).Should().BeFalse();
    }

    [Fact]
    public async Task An_overview_connection_ends_with_its_subject()
    {
        await SeedAsync(subjectActive: false);
        Reaches(Tenant);

        (await Verifier().StillHoldsAsync(Overview(Tenant))).Should().BeFalse();
    }

    /// <summary>
    /// A connection is proven again from the subject's row, so a session of a remote account proves
    /// data scopes only however the handshake typed it, and it ends with its session.
    /// </summary>
    [Theory]
    [InlineData(AuthType.RemoteSession)]
    [InlineData(AuthType.SessionCookie)]
    public async Task A_remote_persons_session_proves_data_scopes_only_and_ends_with_its_session(AuthType typedAs)
    {
        await SeedAsync(sessions: "browser");
        await UpdateAsync(db => db.Entry(db.Subjects.Single(s => s.Id == _subject)).Property(s => s.Kind).CurrentValue = SubjectKind.Remote);
        Member(new HashSet<string> { Scope.FullAccess }, limitTo24Hours: false);

        var proven = await Verifier().ProveAsync(Credential(typedAs, null, sessionId: "browser"), TenantContext);

        proven!.Scopes.Should().Contain(Scope.GlucoseRead);
        proven.Scopes.Should().NotIntersectWith(Scope.AdministrativePermissions);
        (await StillCoveredAsync(proven)).Should().BeTrue();

        await SignOutAsync("browser");

        (await Verifier().ProveAsync(Credential(typedAs, null, sessionId: "browser"), TenantContext)).Should().BeNull();
    }
}
