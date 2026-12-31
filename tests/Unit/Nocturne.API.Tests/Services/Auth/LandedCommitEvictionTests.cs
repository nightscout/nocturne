using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Identity;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Security;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Auth;

/// <summary>
/// A write whose commit landed and then threw still drops the cached copy of the tenant, session or permission it
/// changed: the caller reads a failure, and every other request reads the row as it is now.
/// </summary>
[Trait("Category", "Unit")]
public sealed class LandedCommitEvictionTests : IDisposable
{
    private const string Slug = "mine";
    private const string Token = "share-token";

    private static readonly CancellationToken Ct = CancellationToken.None;

    private readonly Guid _tenantId = Guid.CreateVersion7();
    private readonly Guid _subjectId = Guid.CreateVersion7();
    private readonly SqliteTestDatabase _db;
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly FirstTransactionFault _fault = TransactionFaultOptions.LandedCommitThrows();

    public LandedCommitEvictionTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(_tenantId, Slug);
        using var db = _db.CreateContext();
        db.Subjects.Add(new SubjectEntity { Id = _subjectId, Name = "Owner", IsActive = true, ApprovalStatus = "Approved" });
        db.SaveChanges();
    }

    public void Dispose()
    {
        _cache.Dispose();
        _db.Dispose();
    }

    private INocturneDbContextFactory Healthy => _db.ContextFactory.AsNocturneFactory();

    private INocturneDbContextFactory Faulty => new SuppliedContextFactory(
        () => new NocturneDbContext(TransactionFaultOptions.RetryingSqlite(_db.Connection, _fault)) { TenantId = _tenantId });

    private GuestSessionCacheService Sessions => new(_cache);

    private GrantRevocationService Revocation => new(Sessions, _cache);

    private TenantMembershipRepository Members => new(Healthy, AccountLinkRoutes.Off);

    private async Task ShouldLandAndThrowAsync(Func<Task> write)
    {
        await write.Should().ThrowAsync<IOException>();
        _fault.Fired.Should().BeTrue();
    }

    private static string[] KeysOf(string slug) =>
        [TenantResolutionMiddleware.TenantCacheKey(slug), TenantResolutionMiddleware.SoleTenantCacheKey, $"scalar-tenant:{slug}"];

    private void ShouldHaveEvicted(IEnumerable<string> keys) =>
        keys.Where(key => _cache.TryGetValue(key, out _)).Should().BeEmpty();

    public static TheoryData<string> TenantWrites => ["update", "docs", "name", "slug", "delete"];

    [Theory]
    [MemberData(nameof(TenantWrites))]
    public async Task A_tenant_write(string write)
    {
        await new TenantRepository(Healthy).SetShareTokenAsync(
            _tenantId, new ShareTokenState(CredentialHash.ShareToken(Token), "cipher", DateTime.UtcNow), Ct);
        string[] keys = [.. KeysOf(Slug), $"share-token:{CredentialHash.ShareToken(Token)}", .. write == "slug" ? KeysOf("other") : []];
        foreach (var key in keys)
            _cache.Set(key, "stale");
        var service = TestTenantService.Build(Faulty, repositoryContexts: Healthy, cache: _cache);

        await ShouldLandAndThrowAsync(() => write switch
        {
            "update" => service.UpdateAsync(_tenantId, "Mine", isActive: false),
            "docs" => service.SetAllowPublicDocsAsync(_tenantId, true),
            "name" => service.SetDisplayNameAsync(_tenantId, "Renamed"),
            "slug" => service.ChangeSlugAsync(_tenantId, "other"),
            _ => service.DeleteAsync(_tenantId),
        });

        ShouldHaveEvicted(keys);
    }

    [Fact]
    public async Task A_tenant_delete_that_landed_and_ran_again_succeeds()
    {
        var fault = new FirstTransactionFault(TransactionFault.AfterCommit);
        var retrying = new SuppliedContextFactory(
            () => new NocturneDbContext(TransactionFaultOptions.RetryingSqlite(_db.Connection, fault)) { TenantId = _tenantId });

        await TestTenantService.Build(retrying, repositoryContexts: Healthy, cache: _cache).DeleteAsync(_tenantId);

        fault.Fired.Should().BeTrue();
        (await new TenantRepository(Healthy).GetAsync(_tenantId, Ct)).Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_new_tenant(bool provisioned)
    {
        foreach (var key in KeysOf("fresh"))
            _cache.Set(key, "stale");
        var service = TestTenantService.Build(
            Faulty, repositoryContexts: Healthy, cache: _cache,
            roles: new TenantRoleService(
                Members, TimeProvider.System, Mock.Of<IMemberInviteRepository>(), new TeamRepository(Healthy), Healthy, Revocation));

        await ShouldLandAndThrowAsync(() => provisioned
            ? service.ProvisionWithOwnerAsync(
                " Fresh", "Fresh", "fresh-owner", "owner@example.test",
                new ProvisionCredentialData(
                    Convert.ToBase64String([1, 2, 3]), Convert.ToBase64String([4, 5, 6]), 0, [], null, Guid.CreateVersion7()),
                oidcIdentity: null)
            : service.CreateWithOwnerAsync(" Fresh", "Fresh", _subjectId));

        ShouldHaveEvicted(KeysOf("fresh"));
    }

    [Fact]
    public async Task A_new_tenant_without_an_owner()
    {
        foreach (var key in KeysOf("fresh"))
            _cache.Set(key, "stale");
        var service = TestTenantService.Build(Healthy, tenants: new CreatesAndThrows(Healthy), cache: _cache);

        var create = () => service.CreateWithoutOwnerAsync(" Fresh", "Fresh");

        await create.Should().ThrowAsync<IOException>();
        ShouldHaveEvicted(KeysOf("fresh"));
    }

    private sealed class CreatesAndThrows(INocturneDbContextFactory contexts) : TenantRepository(contexts)
    {
        public override async Task<Guid> CreateAsync(NewTenant tenant, CancellationToken ct)
        {
            await base.CreateAsync(tenant, ct);
            throw new IOException();
        }
    }

    [Theory]
    [InlineData(OAuthGrantTypes.Guest)]
    [InlineData(OAuthGrantTypes.App)]
    [InlineData(OAuthGrantTypes.Direct)]
    public async Task A_revoked_grant(string kind)
    {
        var grant = new OAuthGrantEntity
        {
            Id = Guid.CreateVersion7(),
            SubjectId = _subjectId,
            GrantType = kind,
            Scopes = [Scope.GlucoseRead],
            Label = kind,
        };
        await using (var db = _db.CreateContext())
        {
            db.OAuthGrants.Add(grant);
            await db.SaveChangesAsync();
        }

        Sessions.Set(_tenantId, grant.Id, new GuestSessionInfo(grant.Id, Guid.Empty, Guid.Empty, [], null, DateTime.UtcNow.AddHours(1)));

        await ShouldLandAndThrowAsync(() => kind switch
        {
            OAuthGrantTypes.Guest => new GuestLinkService(
                Faulty, new OAuthGrantRepository(Healthy), Mock.Of<ITenantMembershipRepository>(), Sessions, Revocation, TimeProvider.System,
                NullLogger<GuestLinkService>.Instance).RevokeAsync(grant.Id, _subjectId),
            OAuthGrantTypes.App => new OAuthGrantService(
                Faulty, new OAuthGrantRepository(Healthy), Mock.Of<IOAuthClientService>(), Revocation,
                new GrantConsentService(NullLogger<GrantConsentService>.Instance), TimeProvider.System,
                NullLogger<OAuthGrantService>.Instance).RevokeGrantAsync(grant.Id),
            _ => new DirectGrantService(
                Faulty, Mock.Of<IAuthAuditService>(), Revocation, TimeProvider.System, NullLogger<DirectGrantService>.Instance)
                .RevokeAsync(pinnedTenantId: null, grant.Id, subjectId: null, ipAddress: null, userAgent: null),
        });

        Sessions.TryGet(_tenantId, grant.Id, out _).Should().BeFalse();
        await using var after = _db.CreateContext();
        (await after.OAuthGrants.AsNoTracking().SingleAsync(g => g.Id == grant.Id)).RevokedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task A_dismissed_guest_link()
    {
        var grant = Guid.CreateVersion7();
        var grants = new Mock<IOAuthGrantRepository>();
        await using (var db = _db.CreateContext())
        {
            db.OAuthGrants.Add(new OAuthGrantEntity
            {
                Id = grant,
                SubjectId = _subjectId,
                GrantType = OAuthGrantTypes.Guest,
                Scopes = [Scope.GlucoseRead],
                RevokedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var stored = await new OAuthGrantRepository(Healthy).GetAsync(grant, Ct);
        grants.Setup(g => g.GetAsync(grant, It.IsAny<CancellationToken>())).ReturnsAsync(stored);
        grants.Setup(g => g.DismissAsync(grant, It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ThrowsAsync(new IOException());
        Sessions.Set(_tenantId, grant, null);

        var dismiss = () => new GuestLinkService(
            Healthy, grants.Object, Mock.Of<ITenantMembershipRepository>(), Sessions, Revocation, TimeProvider.System, NullLogger<GuestLinkService>.Instance)
            .DismissAsync(grant, _subjectId);

        await dismiss.Should().ThrowAsync<IOException>();
        Sessions.TryGet(_tenantId, grant, out _).Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_change_of_a_role(bool deletes)
    {
        var role = Guid.CreateVersion7();
        await using (var db = _db.CreateContext())
        {
            db.TenantRoles.Add(new TenantRoleEntity
            {
                Id = role,
                TenantId = _tenantId,
                Name = "Night",
                Slug = "night",
                Permissions = [Scope.GlucoseRead],
            });
            await db.SaveChangesAsync();
        }

        _cache.Set($"public-permissions:{_tenantId}", "stale");
        var roles = new TenantRoleService(
            new TenantMembershipRepository(Faulty, AccountLinkRoutes.Off), TimeProvider.System,
            Mock.Of<IMemberInviteRepository>(), new TeamRepository(Healthy), Faulty, Revocation);

        await ShouldLandAndThrowAsync(() => deletes
            ? roles.DeleteRoleAsync(_tenantId, role, caller: null, Ct)
            : roles.UpdateRoleAsync(
                _tenantId, role, "Night", null, [], new TenantRoleRead("Night", null, [Scope.GlucoseRead]), [Scope.GlucoseRead], editor: null, allows: null, Ct));

        ShouldHaveEvicted([$"public-permissions:{_tenantId}"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_change_of_a_member(bool removes)
    {
        (await Members.AddMemberAsync(
            new NewTenantMember(_tenantId, _subjectId, [], [Scope.GlucoseRead, Scope.TreatmentsRead]) { How = MembershipJoinHow.Direct, By = null },
            Ct)).Should().BeTrue();
        var member = (await Members.FindMemberAsync(_tenantId, _subjectId, Ct))!;
        var grant = new OAuthGrantEntity
        {
            Id = Guid.CreateVersion7(),
            SubjectId = _subjectId,
            GrantType = OAuthGrantTypes.Direct,
            Scopes = [Scope.GlucoseRead],
        };
        await using (var db = _db.CreateContext())
        {
            db.OAuthGrants.Add(grant);
            await db.SaveChangesAsync();
        }

        _cache.Set($"public-permissions:{_tenantId}", "stale");
        Sessions.Set(_tenantId, grant.Id, new GuestSessionInfo(grant.Id, Guid.Empty, Guid.Empty, [], null, DateTime.UtcNow.AddHours(1)));
        var service = TestTenantService.Build(Faulty, repositoryContexts: Healthy, cache: _cache, revocation: Revocation);

        await ShouldLandAndThrowAsync(() => removes
            ? service.RemoveMemberAsync(_tenantId, _subjectId, allows: null, caller: null, Ct)
            : service.ChangeMemberAsync(
                _tenantId, member.Id, new MemberChange { LimitTo24Hours = true }, at: null, allows: null, caller: null, Ct));

        ShouldHaveEvicted([$"public-permissions:{_tenantId}"]);
        Sessions.TryGet(_tenantId, grant.Id, out _).Should().Be(!removes);
    }
}
