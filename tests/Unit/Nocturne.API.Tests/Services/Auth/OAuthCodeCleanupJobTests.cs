using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Docs;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Infrastructure.Data.Repositories;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Services.Jobs;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Tests.Services.Auth;

/// <summary>
/// The job deletes a tenant's registered client nothing has used within a day, and keeps any client
/// a grant, a live code or the Scalar docs page still names.
/// </summary>
[Trait("Category", "Unit")]
public class OAuthCodeCleanupJobTests : IDisposable
{
    private readonly Guid _tenantA = Guid.CreateVersion7();
    private readonly Guid _tenantB = Guid.CreateVersion7();
    private readonly Guid _subjectId = Guid.CreateVersion7();
    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _seed;

    private static readonly DateTime LongAgo = DateTime.UtcNow - OAuthCodeCleanupJob.UnusedClientRetention - TimeSpan.FromHours(1);

    public OAuthCodeCleanupJobTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(_tenantA);
        _seed = _db.CreateContext(Guid.Empty);
        _seed.Tenants.Add(new TenantEntity { Id = _tenantB, Slug = "tenant-b" });
        _seed.Subjects.Add(new SubjectEntity { Id = _subjectId, Name = "Owner" });
        _seed.SaveChanges();
    }

    private Task RunAsync(Guid tenantId) => RunAsync(tenantId, _seed.AsFactory());

    private static async Task RunAsync(Guid tenantId, INocturneDbContextFactory contexts)
    {
        await using var services = new ServiceCollection()
            .AddSingleton<IOAuthTokenRepository>(new OAuthTokenRepository(contexts))
            .AddSingleton<IOAuthClientRepository>(new OAuthClientRepository(contexts))
            .BuildServiceProvider();
        var started = DateTimeOffset.UtcNow;

        var outcome = await new OAuthCodeCleanupJob(NullLogger<OAuthCodeCleanupJob>.Instance)
            .RunAsync(JobRuns.For(tenantId, services, started), CancellationToken.None);

        outcome.Should().Be(JobOutcome.Resume(null, started + TimeSpan.FromHours(1)));
    }

    private async Task<OAuthClientEntity> ClientAsync(
        Guid tenantId, string clientId, DateTime createdAt, string? softwareId = null)
    {
        var client = new OAuthClientEntity
        {
            Id = Guid.CreateVersion7(),
            ClientId = clientId,
            SoftwareId = softwareId,
            RedirectUris = "[]",
        };
        await using var db = _db.CreateContext(tenantId);
        db.OAuthClients.Add(client);
        await db.SaveChangesAsync();
        await db.OAuthClients.Where(c => c.Id == client.Id)
            .ExecuteUpdateAsync(u => u.SetProperty(c => c.CreatedAt, createdAt));
        return client;
    }

    private async Task<List<string>> RemainingAsync(Guid tenantId)
    {
        await using var db = _db.CreateContext(tenantId);
        return await db.OAuthClients.Select(c => c.ClientId).ToListAsync();
    }

    [Fact]
    public async Task RunAsync_DeletesTheTenantsUnusedClientsOlderThanADay_AndNoOtherTenants()
    {
        await ClientAsync(_tenantA, "unused-a", LongAgo);
        await ClientAsync(_tenantB, "unused-b", LongAgo);

        await RunAsync(_tenantA);

        (await RemainingAsync(_tenantA)).Should().BeEmpty();
        (await RemainingAsync(_tenantB)).Should().Equal("unused-b");
    }

    [Fact]
    public async Task RunAsync_KeepsAnUnusedClientYoungerThanADay()
    {
        await ClientAsync(_tenantA, "young", DateTime.UtcNow - TimeSpan.FromHours(23));

        await RunAsync(_tenantA);

        (await RemainingAsync(_tenantA)).Should().Equal("young");
    }

    [Fact]
    public async Task RunAsync_KeepsAClientWhoseOnlyGrantIsRevoked()
    {
        var client = await ClientAsync(_tenantA, "revoked", LongAgo);
        await using (var db = _db.CreateContext(_tenantA))
        {
            db.OAuthGrants.Add(new OAuthGrantEntity
            {
                Id = Guid.CreateVersion7(),
                ClientEntityId = client.Id,
                SubjectId = _subjectId,
                Scopes = ["glucose.read"],
                GrantType = "app",
                RevokedAt = LongAgo,
            });
            await db.SaveChangesAsync();
        }

        await RunAsync(_tenantA);

        (await RemainingAsync(_tenantA)).Should().Equal("revoked");
    }

    [Fact]
    public async Task RunAsync_KeepsAClientWithALiveAuthorizationCode()
    {
        var client = await ClientAsync(_tenantA, "auth-code", LongAgo);
        await using (var db = _db.CreateContext(_tenantA))
        {
            db.OAuthAuthorizationCodes.Add(new OAuthAuthorizationCodeEntity
            {
                Id = Guid.CreateVersion7(),
                ClientEntityId = client.Id,
                SubjectId = _subjectId,
                CodeHash = "hash",
                RedirectUri = "com.example.app://oauth/callback",
                CodeChallenge = "challenge",
                ExpiresAt = DateTime.UtcNow.AddMinutes(10),
            });
            await db.SaveChangesAsync();
        }

        await RunAsync(_tenantA);

        (await RemainingAsync(_tenantA)).Should().Equal("auth-code");
    }

    [Fact]
    public async Task RunAsync_KeepsAClientWithALiveDeviceCode()
    {
        await ClientAsync(_tenantA, "device-code", LongAgo);
        await using (var db = _db.CreateContext(_tenantA))
        {
            db.OAuthDeviceCodes.Add(new OAuthDeviceCodeEntity
            {
                Id = Guid.CreateVersion7(),
                ClientId = "device-code",
                DeviceCodeHash = "hash",
                UserCode = "ABCD1234",
                Scopes = ["glucose.read"],
                ExpiresAt = DateTime.UtcNow.AddMinutes(10),
            });
            await db.SaveChangesAsync();
        }

        await RunAsync(_tenantA);

        (await RemainingAsync(_tenantA)).Should().Equal("device-code");
    }

    [Fact]
    public async Task RunAsync_DeletesAClientWhoseOnlyCodeHasExpired()
    {
        await ClientAsync(_tenantA, "expired-code", LongAgo);
        await using (var db = _db.CreateContext(_tenantA))
        {
            db.OAuthDeviceCodes.Add(new OAuthDeviceCodeEntity
            {
                Id = Guid.CreateVersion7(),
                ClientId = "expired-code",
                DeviceCodeHash = "hash",
                UserCode = "EFGH5678",
                Scopes = ["glucose.read"],
                ExpiresAt = LongAgo,
            });
            await db.SaveChangesAsync();
        }

        await RunAsync(_tenantA);

        (await RemainingAsync(_tenantA)).Should().BeEmpty();
    }

    [Fact]
    public async Task RunAsync_DeletesTheTenantsRefreshTokensExpiredBeyondTheBuffer()
    {
        await using (var db = _db.CreateContext(_tenantA))
        {
            var grant = new OAuthGrantEntity
            {
                Id = Guid.CreateVersion7(),
                SubjectId = _subjectId,
                Scopes = ["glucose.read"],
                GrantType = "app",
            };
            db.OAuthGrants.Add(grant);
            db.OAuthRefreshTokens.AddRange(
                new OAuthRefreshTokenEntity { GrantId = grant.Id, TokenHash = "long-expired", ExpiresAt = LongAgo },
                new OAuthRefreshTokenEntity { GrantId = grant.Id, TokenHash = "just-expired", ExpiresAt = DateTime.UtcNow.AddMinutes(-1) },
                new OAuthRefreshTokenEntity { GrantId = grant.Id, TokenHash = "live", ExpiresAt = DateTime.UtcNow.AddDays(1) });
            await db.SaveChangesAsync();
        }

        await RunAsync(_tenantA);

        await using var check = _db.CreateContext(_tenantA);
        (await check.OAuthRefreshTokens.Select(t => t.TokenHash).ToListAsync())
            .Should().BeEquivalentTo("just-expired", "live");
    }

    [Fact]
    public async Task RunAsync_DeletesRefreshTokensInBatchesUntilOneComesBackShort()
    {
        var started = DateTimeOffset.UtcNow;
        var cutoff = started.UtcDateTime - OAuthCodeCleanupJob.RetentionBuffer;
        var tokens = new Mock<IOAuthTokenRepository>(MockBehavior.Strict);
        tokens.Setup(t => t.DeleteExpiredCodesAsync(_tenantA, cutoff, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ExpiredCodeDeletion(0, 0));
        tokens.SetupSequence(t => t.DeleteExpiredRefreshTokensAsync(
                _tenantA, cutoff, OAuthCodeCleanupJob.RefreshTokenBatchSize, It.IsAny<CancellationToken>()))
            .ReturnsAsync(OAuthCodeCleanupJob.RefreshTokenBatchSize)
            .ReturnsAsync(OAuthCodeCleanupJob.RefreshTokenBatchSize)
            .ReturnsAsync(3);
        await using var services = new ServiceCollection()
            .AddSingleton(tokens.Object)
            .AddSingleton(Mock.Of<IOAuthClientRepository>())
            .BuildServiceProvider();

        await new OAuthCodeCleanupJob(NullLogger<OAuthCodeCleanupJob>.Instance)
            .RunAsync(JobRuns.For(_tenantA, services, started), CancellationToken.None);

        tokens.Verify(
            t => t.DeleteExpiredRefreshTokensAsync(
                _tenantA, cutoff, OAuthCodeCleanupJob.RefreshTokenBatchSize, It.IsAny<CancellationToken>()),
            Times.Exactly(3));
    }

    [Fact]
    public async Task RunAsync_KeepsTheScalarClient()
    {
        await ClientAsync(_tenantA, "scalar", LongAgo, ScalarAuthProvider.ScalarSoftwareId);

        await RunAsync(_tenantA);

        (await RemainingAsync(_tenantA)).Should().Equal("scalar");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsync_ADatabaseFailure_FailsTheRunSoTheLedgerRetriesIt(bool retriesExhausted)
    {
        await ClientAsync(_tenantA, "unused-a", LongAgo);
        var contexts = new FailingForTenantFactory(_seed.AsFactory(), _tenantA, retriesExhausted);

        var act = () => RunAsync(_tenantA, contexts);

        await act.Should().ThrowAsync<Exception>();
        (await RemainingAsync(_tenantA)).Should().Equal("unused-a");
    }

    [Fact]
    public async Task StepUpTokenCleanup_DeletesTokensExpiredBeyondTheBuffer()
    {
        await using (var db = _db.CreateContext(Guid.Empty))
        {
            db.TotpStepUpTokens.AddRange(
                new TotpStepUpTokenEntity { Id = Guid.CreateVersion7(), SubjectId = _subjectId, ExpiresAt = LongAgo },
                new TotpStepUpTokenEntity { Id = Guid.CreateVersion7(), SubjectId = _subjectId, ExpiresAt = DateTime.UtcNow.AddMinutes(5) });
            await db.SaveChangesAsync();
        }

        await using var services = new ServiceCollection().AddSingleton(_seed.AsFactory()).BuildServiceProvider();
        var started = DateTimeOffset.UtcNow;
        var outcome = await new OAuthStepUpTokenCleanupJob(NullLogger<OAuthStepUpTokenCleanupJob>.Instance)
            .RunAsync(JobRuns.Platform(services, started), CancellationToken.None);

        outcome.Should().Be(JobOutcome.Resume(null, started + TimeSpan.FromHours(1)));
        await using var check = _db.CreateContext(Guid.Empty);
        (await check.TotpStepUpTokens.Select(t => t.ExpiresAt).ToListAsync())
            .Should().ContainSingle().Which.Should().BeAfter(DateTime.UtcNow);
    }

    [Fact]
    public async Task TrustedDeviceCleanup_DeletesOnlyExpiredDevices()
    {
        await using (var db = _db.CreateContext(Guid.Empty))
        {
            db.TrustedDevices.AddRange(
                new TrustedDeviceEntity { Id = Guid.CreateVersion7(), SubjectId = _subjectId, TokenHash = "expired", ExpiresAt = LongAgo },
                new TrustedDeviceEntity { Id = Guid.CreateVersion7(), SubjectId = _subjectId, TokenHash = "live", ExpiresAt = DateTime.UtcNow.AddDays(5) });
            await db.SaveChangesAsync();
        }

        await using var services = new ServiceCollection().AddSingleton(_seed.AsFactory()).BuildServiceProvider();
        var started = DateTimeOffset.UtcNow;
        var outcome = await new TrustedDeviceCleanupJob(NullLogger<TrustedDeviceCleanupJob>.Instance)
            .RunAsync(JobRuns.Platform(services, started), CancellationToken.None);

        outcome.Should().Be(JobOutcome.Resume(null, started + TimeSpan.FromHours(24)));
        await using var check = _db.CreateContext(Guid.Empty);
        (await check.TrustedDevices.Select(d => d.TokenHash).ToListAsync())
            .Should().Equal("live");
    }

    [Fact]
    public async Task SpentPasskeyChallengeCleanup_DeletesOnlyChallengesExpiredBeyondTheBuffer()
    {
        var started = DateTimeOffset.UtcNow;
        var challenges = new SpentPasskeyChallengeRepository(_seed.AsFactory());
        await challenges.TrySpendAsync("long-expired", started.UtcDateTime - OAuthCodeCleanupJob.RetentionBuffer - TimeSpan.FromMinutes(1), default);
        await challenges.TrySpendAsync("just-expired", started.UtcDateTime - TimeSpan.FromMinutes(1), default);
        await challenges.TrySpendAsync("live", started.UtcDateTime + TimeSpan.FromMinutes(5), default);

        await using var services = new ServiceCollection()
            .AddSingleton<ISpentPasskeyChallengeRepository>(challenges)
            .BuildServiceProvider();
        var outcome = await new SpentPasskeyChallengeCleanupJob(NullLogger<SpentPasskeyChallengeCleanupJob>.Instance)
            .RunAsync(JobRuns.Platform(services, started), CancellationToken.None);

        outcome.Should().Be(JobOutcome.Resume(null, started + TimeSpan.FromHours(1)));
        await using var check = _db.CreateContext(Guid.Empty);
        (await check.SpentPasskeyChallenges.Select(c => c.Challenge).OrderBy(c => c).ToListAsync())
            .Should().Equal("just-expired", "live");
    }

    [Fact]
    public async Task SpentPasskeyChallengeCleanup_DeletesInBatchesUntilABatchComesBackShort()
    {
        var started = DateTimeOffset.UtcNow;
        var cutoff = started.UtcDateTime - OAuthCodeCleanupJob.RetentionBuffer;
        var challenges = new Mock<ISpentPasskeyChallengeRepository>(MockBehavior.Strict);
        challenges.SetupSequence(c => c.DeleteExpiredAsync(cutoff, SpentPasskeyChallengeCleanupJob.BatchSize, It.IsAny<CancellationToken>()))
            .ReturnsAsync(SpentPasskeyChallengeCleanupJob.BatchSize)
            .ReturnsAsync(SpentPasskeyChallengeCleanupJob.BatchSize)
            .ReturnsAsync(3);

        await using var services = new ServiceCollection().AddSingleton(challenges.Object).BuildServiceProvider();
        await new SpentPasskeyChallengeCleanupJob(NullLogger<SpentPasskeyChallengeCleanupJob>.Instance)
            .RunAsync(JobRuns.Platform(services, started), CancellationToken.None);

        challenges.Verify(
            c => c.DeleteExpiredAsync(cutoff, SpentPasskeyChallengeCleanupJob.BatchSize, It.IsAny<CancellationToken>()),
            Times.Exactly(3));
    }

    public void Dispose()
    {
        _seed.Dispose();
        _db.Dispose();
    }

    private sealed class TenantDatabaseException : DbException;

    private sealed class FailingForTenantFactory(
        INocturneDbContextFactory inner, Guid failingTenant, bool retriesExhausted)
        : INocturneDbContextFactory
    {
        public ValueTask<NocturneDbContext> CreateAsync(CancellationToken ct = default) => inner.CreateAsync(ct);

        public ValueTask<NocturneDbContext> CreateForTenantAsync(Guid tenantId, CancellationToken ct = default) =>
            tenantId == failingTenant
                ? throw (retriesExhausted
                    ? new RetryLimitExceededException("retry limit", new TenantDatabaseException())
                    : new TenantDatabaseException())
                : inner.CreateForTenantAsync(tenantId, ct);

        public ValueTask<NocturneDbContext> CreateForSubjectAsync(Guid subjectId, CancellationToken ct = default) =>
            inner.CreateForSubjectAsync(subjectId, ct);

        public ValueTask<NocturneDbContext> CreatePlatformAsync(CancellationToken ct = default) =>
            inner.CreatePlatformAsync(ct);

        public ValueTask<NocturneDbContext> CreateSystemPinnedAsync(Guid tenantId, CancellationToken ct = default) =>
            inner.CreateSystemPinnedAsync(tenantId, ct);
    }
}
