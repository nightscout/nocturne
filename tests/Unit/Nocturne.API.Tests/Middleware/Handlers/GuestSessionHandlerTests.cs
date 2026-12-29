using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Middleware.Handlers;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.Auth;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Infrastructure.Data.Repositories;
using Xunit;

namespace Nocturne.API.Tests.Middleware.Handlers;

/// <summary>
/// Verifies that <see cref="GuestSessionHandler"/> only authenticates a guest session on the
/// tenant its grant belongs to, and that a revoked grant stops authenticating without waiting
/// for the session cache to expire.
/// </summary>
public class GuestSessionHandlerTests
{
    private const string CookieName = "nocturne-guest-session";

    private readonly Guid _tenantId = Guid.CreateVersion7();
    private readonly Guid _otherTenantId = Guid.CreateVersion7();
    private readonly Guid _dataOwnerId = Guid.CreateVersion7();

    private readonly string _dbName = Guid.NewGuid().ToString();
    private readonly DbContextOptions<NocturneDbContext> _dbOptions;
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly GuestSessionCacheService _sessionCache;
    private readonly GuestSessionHandler _handler;

    public GuestSessionHandlerTests()
    {
        _dbOptions = new DbContextOptionsBuilder<NocturneDbContext>()
            .UseInMemoryDatabase(databaseName: _dbName)
            .Options;

        using (var seed = new NocturneDbContext(_dbOptions))
        {
            seed.Tenants.Add(new TenantEntity { Id = _tenantId, Slug = "acme", DisplayName = "Acme" });
            seed.Tenants.Add(new TenantEntity { Id = _otherTenantId, Slug = "other", DisplayName = "Other" });
            seed.SaveChanges();
        }

        _sessionCache = new GuestSessionCacheService(new MemoryCache(new MemoryCacheOptions()));

        // Mirrors the request pipeline: the handler sets the tenant on the scope's accessor and
        // every context the scope's factory creates reads it, so the grant lookup is tenant-filtered.
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(_sessionCache);
        services.AddMemoryCache();
        services.AddScoped<ITenantAccessor, HttpContextTenantAccessor>();
        services.AddDbContextFactory<NocturneDbContext>(o => o.UseInMemoryDatabase(_dbName));
        services.AddDataServices();
        services.AddSingleton<TimeProvider>(_time);
        services.AddSingleton(AccountLinkRoutes.Off);
        services.AddSingleton(new LinkMaker().Members);
        services.AddScoped<IGuestLinkService, GuestLinkService>();
        services.AddScoped<GrantRevocationService>();
        var provider = services.BuildServiceProvider();

        _handler = new GuestSessionHandler(
            new EphemeralDataProtectionProvider(),
            provider.GetRequiredService<IServiceScopeFactory>(),
            _sessionCache,
            _time,
            NullLogger<GuestSessionHandler>.Instance);
    }

    [Fact]
    public async Task NoCookie_Skips()
    {
        var result = await _handler.AuthenticateAsync(BuildContext(_tenantId, cookie: null));

        result.ShouldSkip.Should().BeTrue();
        result.Succeeded.Should().BeFalse();
    }

    [Fact]
    public async Task ActivatedGrant_OnItsOwnTenant_Authenticates()
    {
        var grantId = await SeedActivatedGrantAsync(_tenantId);
        var cookie = ProtectCookie(grantId);

        var result = await _handler.AuthenticateAsync(BuildContext(_tenantId, cookie));

        result.Succeeded.Should().BeTrue();
        result.AuthContext!.AuthType.Should().Be(AuthType.Guest);
        result.AuthContext.ActingAsSubjectId.Should().Be(_dataOwnerId);
    }

    /// <summary>
    /// A guest session authenticates with no subject of its own, so the audit trail has to name it
    /// by the grant it presented; a constant would put every guest of every tenant on one row key.
    /// </summary>
    [Fact]
    public async Task AuthenticatedGuest_IsIdentifiedByItsGrantInTheAuditTrail()
    {
        var grantId = await SeedActivatedGrantAsync(_tenantId);
        var otherGrantId = await SeedActivatedGrantAsync(_tenantId);

        var result = await _handler.AuthenticateAsync(BuildContext(_tenantId, ProtectCookie(grantId)));
        var other = await _handler.AuthenticateAsync(BuildContext(_tenantId, ProtectCookie(otherGrantId)));

        var actor = AuthAuditActor.FromCallerOtherThan(result.AuthContext, subjectId: null);
        var otherActor = AuthAuditActor.FromCallerOtherThan(other.AuthContext, subjectId: null);

        actor.Should().NotBeNull();
        actor!.Credential.Should().Be($"Guest:{grantId}");
        actor.SubjectId.Should().BeNull();
        otherActor!.Credential.Should().NotBe(actor.Credential);
    }

    [Fact]
    public async Task SessionWarmedOnOneTenant_IsRejectedOnAnother()
    {
        var grantId = await SeedActivatedGrantAsync(_tenantId);
        var cookie = ProtectCookie(grantId);

        // Warm the cache on the grant's own tenant, then replay the same cookie at another
        // tenant's host inside the cache TTL.
        (await _handler.AuthenticateAsync(BuildContext(_tenantId, cookie))).Succeeded.Should().BeTrue();

        var result = await _handler.AuthenticateAsync(BuildContext(_otherTenantId, cookie));

        result.Succeeded.Should().BeFalse();
        result.ShouldSkip.Should().BeFalse();

        // The legitimate tenant's session is unaffected.
        (await _handler.AuthenticateAsync(BuildContext(_tenantId, cookie))).Succeeded.Should().BeTrue();
    }

    [Fact]
    public async Task CachedSessionBelongingToAnotherTenant_IsRejected()
    {
        // Cached under the requested tenant's key but carrying another tenant's grant: the
        // handler's own comparison must reject it regardless of how it got into the cache.
        var grantId = await SeedActivatedGrantAsync(_tenantId);
        var cookie = ProtectCookie(grantId);
        _sessionCache.Set(_otherTenantId, grantId, new GuestSessionInfo(
            grantId,
            _tenantId,
            _dataOwnerId,
            [Scope.GlucoseRead],
            "Caregiver",
            DateTime.UtcNow.AddHours(1)));

        var result = await _handler.AuthenticateAsync(BuildContext(_otherTenantId, cookie));

        result.Succeeded.Should().BeFalse();
        result.ShouldSkip.Should().BeFalse();
    }

    [Fact]
    public async Task NoResolvedTenant_IsRejected()
    {
        var grantId = await SeedActivatedGrantAsync(_tenantId);
        var cookie = ProtectCookie(grantId);

        var result = await _handler.AuthenticateAsync(BuildContext(tenantId: null, cookie));

        result.Succeeded.Should().BeFalse();
        result.ShouldSkip.Should().BeFalse();
    }

    [Fact]
    public async Task NoResolvedTenant_KeepsTheCookie()
    {
        // The guest cookie is host-only, so on a single-tenant apex it also reaches that apex's
        // cross-tenant paths. Clearing it there signed the guest out on their next page.
        var grantId = await SeedActivatedGrantAsync(_tenantId);
        var context = BuildContext(tenantId: null, ProtectCookie(grantId));

        await _handler.AuthenticateAsync(context);

        context.Response.Headers.SetCookie.ToString().Should().NotContain(CookieName);
    }

    private async Task CapAsync(DateTime notAfter)
    {
        await using var ctx = new NocturneDbContext(_dbOptions) { TenantId = _tenantId };
        await using var unit = await DbUnitOfWork.OpenForTenantAsync(ctx.AsFactory(), _tenantId);
        var capped = await new OAuthGrantRepository(unit).CapGrantsCreatedByAsync(
            _dataOwnerId, notAfter, DateTime.UtcNow, CancellationToken.None);
        await unit.Context.SaveChangesAsync();
        new GrantRevocationService(_sessionCache, new MemoryCache(new MemoryCacheOptions())).EvictAtEnd(unit, capped);
    }

    [Fact]
    public async Task CappedGrant_WithASessionCachedBeforeTheCap_IsRejectedOnceItsNewExpiryHasPassed()
    {
        var grantId = await SeedActivatedGrantAsync(_tenantId);
        var cookie = ProtectCookie(grantId);
        (await _handler.AuthenticateAsync(BuildContext(_tenantId, cookie))).Succeeded.Should().BeTrue();

        await CapAsync(DateTime.UtcNow.AddMinutes(-1));

        var result = await _handler.AuthenticateAsync(BuildContext(_tenantId, cookie));
        result.Succeeded.Should().BeFalse();
        result.ShouldSkip.Should().BeFalse();
    }

    [Fact]
    public async Task CappedGrant_WithASessionCachedBeforeTheCap_AuthenticatesUntilItsNewExpiry()
    {
        var grantId = await SeedActivatedGrantAsync(_tenantId);
        var cookie = ProtectCookie(grantId);
        (await _handler.AuthenticateAsync(BuildContext(_tenantId, cookie))).Succeeded.Should().BeTrue();
        var newExpiry = DateTime.UtcNow.AddHours(1);

        await CapAsync(newExpiry);

        var result = await _handler.AuthenticateAsync(BuildContext(_tenantId, cookie));
        result.Succeeded.Should().BeTrue();
        result.AuthContext!.ExpiresAt.Should().Be(new DateTimeOffset(newExpiry, TimeSpan.Zero));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(0)]
    public async Task CachedSession_PastItsExpiry_IsRefusedWhileStillInTheCache(int secondsAfterExpiry)
    {
        var grantId = await SeedActivatedGrantAsync(_tenantId);
        var cookie = ProtectCookie(grantId);
        (await _handler.AuthenticateAsync(BuildContext(_tenantId, cookie))).Succeeded.Should().BeTrue();
        _sessionCache.TryGet(_tenantId, grantId, out var cached).Should().BeTrue();
        cached.Should().NotBeNull();

        _time.SetUtcNow(new DateTimeOffset(cached!.ExpiresAt, TimeSpan.Zero).AddSeconds(secondsAfterExpiry));
        _sessionCache.TryGet(_tenantId, grantId, out var stillCached).Should().BeTrue();
        stillCached.Should().BeSameAs(cached);

        var result = await _handler.AuthenticateAsync(BuildContext(_tenantId, cookie));

        result.Succeeded.Should().BeFalse();
        result.ShouldSkip.Should().BeFalse();
    }

    [Fact]
    public async Task CachedSession_BeforeItsExpiry_IsAnsweredFromTheCache()
    {
        // The grant is in no table, so only the cache can answer for it.
        var grantId = Guid.CreateVersion7();
        var expiresAt = _time.GetUtcNow().UtcDateTime.AddMinutes(10);
        _sessionCache.Set(_tenantId, grantId, new GuestSessionInfo(
            grantId, _tenantId, _dataOwnerId, [Scope.GlucoseRead], "Caregiver", expiresAt));
        _time.Advance(TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(1));

        var result = await _handler.AuthenticateAsync(BuildContext(_tenantId, ProtectCookie(grantId)));

        result.Succeeded.Should().BeTrue();
        result.AuthContext!.ExpiresAt.Should().Be(new DateTimeOffset(expiresAt, TimeSpan.Zero));
    }

    [Fact]
    public async Task RevokedGrant_IsRejectedWithoutWaitingForCacheExpiry()
    {
        var grantId = await SeedActivatedGrantAsync(_tenantId);
        var cookie = ProtectCookie(grantId);

        (await _handler.AuthenticateAsync(BuildContext(_tenantId, cookie))).Succeeded.Should().BeTrue();

        await using (var ctx = new NocturneDbContext(_dbOptions) { TenantId = _tenantId })
        {
            var service = new GuestLinkService(
                ctx.AsFactory(), new OAuthGrantRepository(ctx.AsFactory()), new LinkMaker().Members, _sessionCache, new GrantRevocationService(_sessionCache, new MemoryCache(new MemoryCacheOptions())), _time, NullLogger<GuestLinkService>.Instance);
            (await service.RevokeAsync(grantId, _dataOwnerId)).Should().BeTrue();
        }

        var result = await _handler.AuthenticateAsync(BuildContext(_tenantId, cookie));

        result.Succeeded.Should().BeFalse();
        result.ShouldSkip.Should().BeFalse();
    }

    private async Task PauseMakerAsync(DateTime? pausedAt)
    {
        await using var ctx = new NocturneDbContext(_dbOptions) { TenantId = _tenantId };
        var member = await ctx.TenantMembers.FirstOrDefaultAsync(m => m.TenantId == _tenantId && m.SubjectId == _dataOwnerId);
        if (member is null)
        {
            member = new TenantMemberEntity { Id = Guid.CreateVersion7(), TenantId = _tenantId, SubjectId = _dataOwnerId };
            ctx.TenantMembers.Add(member);
        }

        member.PausedAt = pausedAt;
        await ctx.SaveChangesAsync();
    }

    private GuestLinkService Links(NocturneDbContext ctx) => new(
        ctx.AsFactory(), new OAuthGrantRepository(ctx.AsFactory()), new LinkMaker().Members, _sessionCache,
        new GrantRevocationService(_sessionCache, new MemoryCache(new MemoryCacheOptions())), _time, NullLogger<GuestLinkService>.Instance);

    [Fact]
    public async Task PausedMaker_KeepsTheCookie_AndTheSameCookieWorksAgainAtOnceAfterTheResume()
    {
        var grantId = await SeedActivatedGrantAsync(_tenantId);
        var cookie = ProtectCookie(grantId);
        await PauseMakerAsync(DateTime.UtcNow);

        for (var request = 0; request < 2; request++)
        {
            var context = BuildContext(_tenantId, cookie);
            var paused = await _handler.AuthenticateAsync(context);

            paused.Succeeded.Should().BeFalse();
            paused.ShouldSkip.Should().BeFalse();
            context.Response.Headers.SetCookie.ToString().Should().BeEmpty();
        }

        await PauseMakerAsync(pausedAt: null);

        (await _handler.AuthenticateAsync(BuildContext(_tenantId, cookie))).Succeeded.Should().BeTrue(
            "nothing about the pause was cached");
    }

    [Fact]
    public async Task RevokedLinkOfAPausedMaker_ClearsTheCookie()
    {
        var grantId = await SeedActivatedGrantAsync(_tenantId);
        await PauseMakerAsync(DateTime.UtcNow);
        await using (var ctx = new NocturneDbContext(_dbOptions) { TenantId = _tenantId })
            (await Links(ctx).RevokeAsync(grantId, _dataOwnerId)).Should().BeTrue();
        var context = BuildContext(_tenantId, ProtectCookie(grantId));

        (await _handler.AuthenticateAsync(context)).Succeeded.Should().BeFalse();

        context.Response.Headers.SetCookie.ToString().Should().Contain(CookieName);
    }

    [Fact]
    public async Task CodeOfAPausedMaker_IsNotRedeemedNorSpent()
    {
        await using var ctx = new NocturneDbContext(_dbOptions) { TenantId = _tenantId };
        var links = Links(ctx);
        var code = (await links.CreateGuestLinkAsync(
            _dataOwnerId, new CredentialMaker(_dataOwnerId, null, ReadAsMember: false), "Caregiver", "https://acme.example.test",
            Unbounded(), caller: null)).Code;
        await PauseMakerAsync(DateTime.UtcNow);

        (await links.HasRedeemableCodeAsync()).Should().BeFalse();
        var refused = await links.ActivateAsync(code, "1.2.3.4", "TestAgent");
        refused.Success.Should().BeFalse();
        refused.Error.Should().Be("This guest link does not work now. Try again later.");
        (await links.ActivateAsync("ABC-DEFG", "1.2.3.4", "TestAgent")).Error.Should().Be("Invalid or expired code");

        await PauseMakerAsync(pausedAt: null);

        (await links.HasRedeemableCodeAsync()).Should().BeTrue();
        (await links.ActivateAsync(code, "1.2.3.4", "TestAgent")).Success.Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClampedGuestLink_AuthenticatesClamped(bool limitTo24Hours)
    {
        // The guest branch of MemberScopeMiddleware never reads a membership, so the grant's own
        // limit is the only thing that can clamp a guest.
        var grantId = await SeedActivatedGrantAsync(_tenantId, limitTo24Hours);

        var result = await _handler.AuthenticateAsync(BuildContext(_tenantId, ProtectCookie(grantId)));

        result.Succeeded.Should().BeTrue();
        result.AuthContext!.LimitTo24Hours.Should().Be(limitTo24Hours);
    }

    private static IReadOnlySet<string> Unbounded() =>
        new HashSet<string>(StringComparer.Ordinal) { Scope.FullAccess };

    private async Task<Guid> SeedActivatedGrantAsync(Guid tenantId, bool limitTo24Hours = false)
    {
        await using var ctx = new NocturneDbContext(_dbOptions) { TenantId = tenantId };
        var service = new GuestLinkService(
            ctx.AsFactory(), new OAuthGrantRepository(ctx.AsFactory()), new LinkMaker().Members, _sessionCache, new GrantRevocationService(_sessionCache, new MemoryCache(new MemoryCacheOptions())), _time, NullLogger<GuestLinkService>.Instance);

        var created = await service.CreateGuestLinkAsync(
            _dataOwnerId, new CredentialMaker(_dataOwnerId, null, ReadAsMember: false), "Caregiver", "https://acme.example.test",
            Unbounded(), limitTo24Hours: limitTo24Hours);
        var activation = await service.ActivateAsync(created.Code, "1.2.3.4", "TestAgent");

        activation.Success.Should().BeTrue();
        return activation.Session!.GrantId;
    }

    /// <summary>
    /// Produces a cookie value using the handler's own protector.
    /// </summary>
    private string ProtectCookie(Guid grantId)
    {
        var writer = new DefaultHttpContext();
        _handler.SetGuestSessionCookie(writer, grantId, DateTime.UtcNow.AddHours(1));

        var setCookie = writer.Response.Headers.SetCookie.ToString();
        return setCookie.Split(';')[0].Split('=', 2)[1];
    }

    private static DefaultHttpContext BuildContext(Guid? tenantId, string? cookie)
    {
        var context = new DefaultHttpContext();
        if (cookie is not null)
        {
            context.Request.Headers["Cookie"] = $"{CookieName}={cookie}";
        }
        if (tenantId is not null)
        {
            context.Items["TenantContext"] =
                new TenantContext(tenantId.Value, "acme", "Acme", IsActive: true, IsDemo: false);
        }
        return context;
    }
}
