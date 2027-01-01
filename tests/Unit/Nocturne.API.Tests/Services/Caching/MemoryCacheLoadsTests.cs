using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nocturne.API.Extensions;
using Nocturne.API.Middleware.Handlers;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Caching;
using Nocturne.API.Services.Docs;
using Nocturne.API.Services.Wrapped;
using Nocturne.API.Tests.Services.Docs;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data.Security;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Caching;

/// <summary>
/// A read that a write overlaps: the read has its answer, the write commits and evicts, and only then does the read
/// go on to store. Nothing may be stored, or the replaced answer is served for its full life.
/// </summary>
[Trait("Category", "Unit")]
public sealed class MemoryCacheLoadsTests : IDisposable
{
    private const string Key = "key";
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(1);

    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly Guid _tenantId = Guid.CreateVersion7();

    public void Dispose() => _cache.Dispose();

    /// <summary>The first read answers <c>before</c>, but only once released; each later one answers <c>after</c> at once.</summary>
    private sealed class HeldRead<T>(T before, T after)
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _reads;

        public async Task<T> ReadAsync()
        {
            if (Interlocked.Increment(ref _reads) > 1)
                return after;

            _started.SetResult();
            await _released.Task;
            return before;
        }

        /// <summary>Runs <paramref name="evict"/> while <paramref name="reader"/> is held in its read, and returns the reader's answer.</summary>
        public async Task<TAnswer> OverlapAsync<TAnswer>(Func<Task<TAnswer>> reader, Action evict)
        {
            var reading = reader();
            await _started.Task.WaitAsync(Eventually.DefaultPatience);
            evict();
            _released.SetResult();
            return await reading;
        }
    }

    private Task<string?> ReadAsync(string? value, TimeSpan? ttl) =>
        _cache.GetOrLoadAsync(Key, () => Task.FromResult(new LoadedValue<string>(value, ttl)));

    [Fact]
    public async Task ALoadAnEvictionOverlapsAnswersItsCallerAndStoresNothing()
    {
        var read = new HeldRead<LoadedValue<string>>(new("before", Ttl), new("after", Ttl));

        (await read.OverlapAsync(() => _cache.GetOrLoadAsync(Key, read.ReadAsync), () => _cache.Evict(Key))).Should().Be("before");

        _cache.Count.Should().Be(0);
        (await _cache.GetOrLoadAsync(Key, read.ReadAsync)).Should().Be("after");
        _cache.Get(Key).Should().Be("after", "a load that began after the eviction stores");
    }

    [Fact]
    public async Task AnEvictionStopsEveryLoadOfItsKeyAndNoOther()
    {
        var first = new HeldRead<LoadedValue<string>>(new("first", Ttl), default);
        var second = new HeldRead<LoadedValue<string>>(new("second", Ttl), default);
        var other = new HeldRead<LoadedValue<string>>(new("other", Ttl), default);

        await first.OverlapAsync(
            () => _cache.LoadAsync(Key, first.ReadAsync),
            () => second.OverlapAsync(
                () => _cache.LoadAsync(Key, second.ReadAsync),
                () => other.OverlapAsync(
                    () => _cache.LoadAsync("other", other.ReadAsync),
                    () => _cache.Evict(Key)).GetAwaiter().GetResult()).GetAwaiter().GetResult());

        _cache.TryGetValue(Key, out _).Should().BeFalse();
        _cache.Get("other").Should().Be("other");
    }

    [Fact]
    public async Task ALoadBegunAfterAnEvictionStoresWhileTheEvictedOneIsStillHeld()
    {
        var read = new HeldRead<LoadedValue<string>>(new("before", Ttl), new("after", Ttl));

        await read.OverlapAsync(() => _cache.GetOrLoadAsync(Key, read.ReadAsync), () =>
        {
            _cache.Evict(Key);
            _cache.GetOrLoadAsync(Key, read.ReadAsync).GetAwaiter().GetResult().Should().Be("after");
        });

        _cache.Get(Key).Should().Be("after");
    }

    [Fact]
    public async Task ANullIsStoredWithATtlAndNothingIsStoredWithoutOne()
    {
        (await ReadAsync("unstored", ttl: null)).Should().Be("unstored");
        _cache.Count.Should().Be(0);

        (await ReadAsync(null, Ttl)).Should().BeNull();
        (await ReadAsync("later", Ttl)).Should().BeNull("the stored null is the answer");
    }

    [Fact]
    public async Task ALoadThatThrowsLeavesTheKeyLoadable()
    {
        var failing = () => _cache.GetOrLoadAsync<string>(Key, () => throw new InvalidOperationException());

        await failing.Should().ThrowAsync<InvalidOperationException>();
        (await ReadAsync("value", Ttl)).Should().Be("value");
        _cache.Get(Key).Should().Be("value");
    }

    [Fact]
    public async Task PublicAccessTakenAwayMeanwhile_IsNotCached()
    {
        var read = new HeldRead<TenantMemberRecord?>(PublicMember(), after: null);
        var members = new Mock<ITenantMembershipRepository>();
        members.Setup(m => m.FindPublicMemberAsync(_tenantId, It.IsAny<CancellationToken>())).Returns(read.ReadAsync);
        var service = new PublicAccessCacheService(_cache, members.Object, NullLogger<PublicAccessCacheService>.Instance);

        (await read.OverlapAsync(() => service.GetPublicAccessAsync(_tenantId), () => service.Evict(_tenantId))).Should().NotBeNull();

        _cache.Count.Should().Be(0);
        (await service.GetPublicAccessAsync(_tenantId)).Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AGuestSessionRevokedOrPausedMeanwhile_IsNotCached(bool paused)
    {
        var grantId = Guid.CreateVersion7();
        var read = new HeldRead<GuestSessionReading>(
            new(new GuestSessionInfo(grantId, _tenantId, Guid.CreateVersion7(), [Scope.GlucoseRead], "Caregiver", DateTime.UtcNow.AddHours(1)), Paused: false),
            new(null, paused));
        var links = new Mock<IGuestLinkService>();
        links.Setup(l => l.ReadSessionAsync(grantId, It.IsAny<CancellationToken>())).Returns(read.ReadAsync);
        var sessions = new GuestSessionCacheService(_cache);
        var protection = new EphemeralDataProtectionProvider();
        var handler = new GuestSessionHandler(
            protection,
            new ServiceCollection()
                .AddScoped<ITenantAccessor, SettableTenantAccessor>()
                .AddSingleton(links.Object)
                .BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            sessions, TimeProvider.System, NullLogger<GuestSessionHandler>.Instance);

        Task<AuthResult> AuthenticateAsync()
        {
            var context = new DefaultHttpContext();
            context.SetTenantContext(new TenantContext(_tenantId, "acme", "Acme", true, IsDemo: false));
            var cookie = protection.CreateProtector("GuestSession").Protect(grantId.ToString());
            context.Request.Headers.Cookie = $"{GuestSessionHandler.CookieName}={cookie}";
            return handler.AuthenticateAsync(context);
        }

        (await read.OverlapAsync(AuthenticateAsync, () => sessions.Evict(_tenantId, grantId))).Succeeded.Should().BeTrue();

        _cache.Count.Should().Be(0);
        (await AuthenticateAsync()).Succeeded.Should().BeFalse();
    }

    [Fact]
    public async Task ATenantDeactivatedMeanwhile_IsNotCachedUnderItsSlug()
    {
        var read = new HeldRead<TenantRecord?>(Tenant(isActive: true), Tenant(isActive: false));
        var tenants = new Mock<ITenantRepository>();
        tenants.Setup(t => t.FindBySlugAsync("acme", It.IsAny<CancellationToken>())).Returns(read.ReadAsync);

        (await read.OverlapAsync(
            () => ResolveAsync("acme.nocturne.run", tenants.Object), () => TenantCacheEviction.Evict(_cache, "acme"))).Should().BeTrue();

        _cache.Count.Should().Be(0);
        (await ResolveAsync("acme.nocturne.run", tenants.Object)).Should().BeFalse();
    }

    [Fact]
    public async Task ATenantDeactivatedMeanwhile_IsNotCachedForTheApex()
    {
        var read = new HeldRead<TenantRecord?>(Tenant(isActive: true), after: null);
        var tenants = new Mock<ITenantRepository>();
        tenants.Setup(t => t.FindSoleTenantAsync(It.IsAny<CancellationToken>())).Returns(read.ReadAsync);

        (await read.OverlapAsync(
            () => ResolveAsync("nocturne.run", tenants.Object), () => TenantCacheEviction.Evict(_cache, "acme"))).Should().BeTrue();

        _cache.Count.Should().Be(0);
        (await ResolveAsync("nocturne.run", tenants.Object)).Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ATenantDeactivatedMeanwhile_IsNotCachedUnderItsShareToken(bool recordsAccess)
    {
        const string token = "k7m2q9x4r3wt";
        var hash = CredentialHash.ShareToken(token);
        var read = new HeldRead<TenantRecord?>(Tenant(isActive: true), Tenant(isActive: false));
        var tenants = new Mock<ITenantRepository>();
        tenants.Setup(t => t.FindByShareTokenHashAsync(hash, It.IsAny<CancellationToken>())).Returns(read.ReadAsync);
        tenants.Setup(t => t.RecordShareAccessAsync(_tenantId, hash, It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var service = new ShareTokenCacheService(_cache, tenants.Object, NullLogger<ShareTokenCacheService>.Instance);
        var resolve = () => recordsAccess
            ? service.ResolveByTokenAsync(token)
            : service.ResolveWithoutRecordingAccessAsync(token, CancellationToken.None);

        (await read.OverlapAsync(resolve, () => TenantCacheEviction.Evict(_cache, "acme", hash)))!.IsActive.Should().BeTrue();

        _cache.Count.Should().Be(0);
        (await resolve())!.IsActive.Should().BeFalse();
    }

    [Theory]
    [InlineData("acme.nocturne.run")]
    [InlineData("nocturne.run")]
    public async Task DocumentationClosedMeanwhile_IsNotCachedAsOpen(string host)
    {
        using var fixture = new DocsTenantFixture();
        var read = new HeldRead<TenantRecord?>(Tenant(publicDocs: true), Tenant(publicDocs: false));
        var tenants = new Mock<ITenantRepository>();
        tenants.Setup(t => t.FindBySlugAsync("acme", It.IsAny<CancellationToken>())).Returns(read.ReadAsync);
        tenants.Setup(t => t.FindSoleTenantAsync(It.IsAny<CancellationToken>())).Returns(read.ReadAsync);
        var provider = fixture.BuildProvider(_cache, tenants.Object);
        var prepare = () => provider.TryPrepareAsync(DocsTenantFixture.BuildContext(host, path: "/openapi/v4.json"));

        (await read.OverlapAsync(prepare, () => TenantCacheEviction.Evict(_cache, "acme"))).Should().BeTrue();

        _cache.Count.Should().Be(0);
        (await prepare()).Should().BeFalse();
    }

    private async Task<bool> ResolveAsync(string host, ITenantRepository tenants)
    {
        var reached = false;
        var middleware = new TenantResolutionMiddleware(
            _ => { reached = true; return Task.CompletedTask; },
            NullLogger<TenantResolutionMiddleware>.Instance,
            Options.Create(new BaseDomainOptions { BaseDomain = "nocturne.run" }),
            _cache);
        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection()
                .AddSingleton<ITenantAccessor>(new SettableTenantAccessor())
                .AddSingleton(tenants)
                .BuildServiceProvider(),
        };
        context.Request.Host = new HostString(host);
        context.Request.Path = "/api/v4/entries";
        await middleware.InvokeAsync(context);
        return reached;
    }

    private TenantRecord Tenant(bool isActive = true, bool publicDocs = false) => new(
        _tenantId, "acme", "Acme", isActive, IsDemo: false, AllowAccessRequests: false, AllowPublicDocs: publicDocs,
        null, null, null, null, null, null, null, null, null, null, null, DateTime.UtcNow, DateTime.UtcNow, null);

    private TenantMemberRecord PublicMember() => new(
        Guid.CreateVersion7(), _tenantId, Guid.CreateVersion7(), "Public", null, SubjectIsActive: true, IsSystemSubject: true,
        IsDemoSubject: false, default, null, IsPlatformAdmin: false, HasConfirmedEmail: false, Roles: [],
        DirectPermissions: [Scope.GlucoseRead], null, null, LimitTo24Hours: false, null, null, null, DateTime.UtcNow, Reasons: []);
}
