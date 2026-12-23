using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Auth;
using Nocturne.API.Tests.Services.Jobs;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Auth;

/// <summary>What a run of <see cref="OAuthRefreshTokenCleanupJob"/> leaves to <see cref="OAuthTokenService"/>, on PostgreSQL as the runtime role.</summary>
[Trait("Category", "Integration")]
public class OAuthRefreshTokenCleanupJobPostgresTests(OAuthRefreshTokenCleanupJobPostgresTests.Database database)
    : IClassFixture<OAuthRefreshTokenCleanupJobPostgresTests.Database>
{
    public sealed class Database() : MigratedDatabase("oauth_refresh_cleanup");

    /// <summary>A tenant with a live grant that was issued the refresh token <paramref name="Token"/>.</summary>
    private sealed record Site(Guid Tenant, Guid Grant, string Token);

    private NocturneDbContext Context(Guid tenant) => TestContexts.Context(database.AppConnectionString, tenant);

    private SuppliedContextFactory Contexts(Guid tenant) => new(() => Context(tenant));

    private static string Hash(string token) => $"hash:{token}";

    private static OAuthGrantService GrantService(SuppliedContextFactory contexts) => new(
        contexts,
        new OAuthGrantRepository(contexts),
        Mock.Of<IOAuthClientService>(),
        new GrantRevocationService(
            new GuestSessionCacheService(new MemoryCache(new MemoryCacheOptions())), new MemoryCache(new MemoryCacheOptions())),
        new GrantConsentService(NullLogger<GrantConsentService>.Instance),
        TimeProvider.System,
        NullLogger<OAuthGrantService>.Instance);

    private OAuthTokenService TokenService(Site site)
    {
        var contexts = Contexts(site.Tenant);
        var jwt = new Mock<IJwtService>();
        jwt.Setup(j => j.HashRefreshToken(It.IsAny<string>())).Returns((string t) => Hash(t));
        jwt.Setup(j => j.GenerateRefreshToken()).Returns(() => Guid.NewGuid().ToString("N"));
        jwt.Setup(j => j.GetAccessTokenLifetime()).Returns(TimeSpan.FromHours(1));
        var subjects = new Mock<ISubjectService>();
        subjects.Setup(s => s.GetSubjectByIdAsync(It.IsAny<Guid>()))
            .ReturnsAsync((Guid id) => new Nocturne.Core.Models.Authorization.Subject { Id = id, Name = "Owner", IsActive = true });
        subjects.Setup(s => s.GetSubjectRolesAsync(It.IsAny<Guid>())).ReturnsAsync(new List<string>());
        return new OAuthTokenService(
            new OAuthTokenRepository(contexts),
            new OAuthGrantRepository(contexts),
            jwt.Object,
            subjects.Object,
            GrantService(contexts),
            Mock.Of<IOAuthTokenRevocationCache>(),
            TimeProvider.System,
            NullLogger<OAuthTokenService>.Instance);
    }

    private async Task<Site> SiteAsync(DateTime expiresAt)
    {
        var tenant = Guid.NewGuid();
        await NpgsqlTestCommands.SeedTenantAsync(database.MigratorConnectionString, tenant);
        var subject = Guid.CreateVersion7();
        await using (var db = Context(tenant))
        {
            db.Subjects.Add(new SubjectEntity { Id = subject, Name = "Owner" });
            await db.SaveChangesAsync();
        }

        var grant = await new OAuthGrantRepository(Contexts(tenant)).CreateAsync(
            new NewOAuthGrant(null, subject, OAuthGrantTypes.Direct, [Scope.GlucoseRead], "App", $"grant-{tenant:N}", null, null, false),
            CancellationToken.None);
        var token = Guid.NewGuid().ToString("N");
        await new OAuthTokenRepository(Contexts(tenant)).StoreRefreshTokenAsync(
            new NewOAuthRefreshToken(tenant, grant, Hash(token), expiresAt), CancellationToken.None);
        return new Site(tenant, grant, token);
    }

    private async Task RunJobAsync(Site site)
    {
        await using var services = new ServiceCollection()
            .AddSingleton<IOAuthTokenRepository>(new OAuthTokenRepository(Contexts(Guid.Empty)))
            .BuildServiceProvider();
        await new OAuthRefreshTokenCleanupJob(NullLogger<OAuthRefreshTokenCleanupJob>.Instance)
            .RunAsync(JobRuns.For(site.Tenant, services), CancellationToken.None);
    }

    private async Task<DateTime?> GrantRevokedAtAsync(Site site)
    {
        await using var db = Context(site.Tenant);
        return (await db.OAuthGrants.AsNoTracking().SingleAsync(g => g.Id == site.Grant)).RevokedAt;
    }

    [Fact]
    public async Task Reuse_of_a_token_rotated_long_ago_still_revokes_its_grant_after_a_run()
    {
        var site = await SiteAsync(expiresAt: DateTime.UtcNow.AddDays(1));
        var service = TokenService(site);
        var rotation = await service.RefreshAccessTokenAsync(site.Token, null);
        rotation.Success.Should().BeTrue();
        await using (var db = Context(site.Tenant))
        {
            await db.OAuthRefreshTokens.Where(t => t.TokenHash == Hash(site.Token))
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, DateTime.UtcNow.AddDays(-60)));
        }

        await RunJobAsync(site);

        (await GrantRevokedAtAsync(site)).Should().BeNull("the grant is live until the reuse");
        (await service.RefreshAccessTokenAsync(site.Token, null)).Error.Should().Be("invalid_grant");
        (await GrantRevokedAtAsync(site)).Should().NotBeNull();
        (await service.RefreshAccessTokenAsync(rotation.RefreshToken!, null)).Error.Should().Be("invalid_grant");
    }

    [Fact]
    public async Task A_token_that_expired_long_ago_goes_and_its_grant_can_still_be_revoked()
    {
        var site = await SiteAsync(expiresAt: DateTime.UtcNow.AddDays(-31));

        await RunJobAsync(site);

        (await new OAuthTokenRepository(Contexts(site.Tenant)).FindRefreshTokenAsync(Hash(site.Token), CancellationToken.None))
            .Should().BeNull();
        (await TokenService(site).RefreshAccessTokenAsync(site.Token, null)).Error.Should().Be("invalid_grant");
        (await GrantRevokedAtAsync(site)).Should().BeNull();

        await GrantService(Contexts(site.Tenant)).RevokeGrantAsync(site.Grant);

        (await GrantRevokedAtAsync(site)).Should().NotBeNull();
    }
}
