using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nocturne.API.Services.Auth;
using Nocturne.API.Tests.Services.Jobs;
using Nocturne.Core.Models.Configuration;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Auth;

/// <summary>What a run of <see cref="RefreshTokenCleanupJob"/> leaves to <see cref="RefreshTokenService"/>, on PostgreSQL as the runtime role.</summary>
[Trait("Category", "Integration")]
public class RefreshTokenCleanupJobPostgresTests(RefreshTokenCleanupJobPostgresTests.Database database)
    : IClassFixture<RefreshTokenCleanupJobPostgresTests.Database>
{
    public sealed class Database() : MigratedDatabase("refresh_token_cleanup");

    private NocturneDbContext Context() => TestContexts.Context(database.AppConnectionString);

    private EfFirstPartyTokenRepository Tokens() => new(new SuppliedContextFactory(Context));

    /// <summary>Tokens that live 90 days, longer than the job keeps an expired one.</summary>
    private RefreshTokenService Service()
    {
        var jwt = new Mock<IJwtService>();
        jwt.Setup(j => j.HashRefreshToken(It.IsAny<string>())).Returns((string t) => $"hash:{t}");
        jwt.Setup(j => j.GenerateRefreshToken()).Returns(() => Guid.NewGuid().ToString("N"));
        return new RefreshTokenService(
            Tokens(),
            jwt.Object,
            Mock.Of<IRotationSuccessorCache>(),
            Options.Create(new JwtOptions { RefreshTokenLifetimeDays = 90 }),
            NullLogger<RefreshTokenService>.Instance);
    }

    private async Task<Guid> SubjectAsync()
    {
        var subject = Guid.CreateVersion7();
        await using var db = Context();
        db.Subjects.Add(new SubjectEntity { Id = subject, Name = "Owner", IsActive = true, LastLoginAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        return subject;
    }

    private async Task RunJobAsync()
    {
        await using var services = new ServiceCollection()
            .AddSingleton<IFirstPartyTokenRepository>(Tokens())
            .BuildServiceProvider();
        await new RefreshTokenCleanupJob(NullLogger<RefreshTokenCleanupJob>.Instance)
            .RunAsync(JobRuns.Platform(services), CancellationToken.None);
    }

    [Fact]
    public async Task Reuse_of_a_token_rotated_long_ago_still_ends_its_session_after_a_run()
    {
        var subject = await SubjectAsync();
        var service = Service();
        var rotated = await service.CreateRefreshTokenAsync(subject, "session");
        var successor = await service.RotateRefreshTokenAsync((await service.RotateRefreshTokenAsync(rotated))!);
        await using (var db = Context())
        {
            await db.RefreshTokens.Where(t => t.TokenHash == $"hash:{rotated}")
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, DateTime.UtcNow.AddDays(-60)));
        }

        await RunJobAsync();

        (await service.ValidateRefreshTokenAsync(successor!)).Should().NotBeNull("the session is live until the reuse");
        (await service.RotateRefreshTokenAsync(rotated)).Should().BeNull();
        (await service.ValidateRefreshTokenAsync(successor!)).Should().BeNull("the reuse ended the session");
    }

    [Fact]
    public async Task A_run_deletes_an_expired_session_and_keeps_a_live_one()
    {
        var subject = await SubjectAsync();
        var service = Service();
        var live = await service.CreateRefreshTokenAsync(subject, "live");
        var expired = await service.CreateRefreshTokenAsync(subject, "expired");
        await using (var db = Context())
        {
            await db.RefreshTokens.Where(t => t.TokenHash == $"hash:{expired}")
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.ExpiresAt, DateTime.UtcNow.AddDays(-31)));
        }

        await RunJobAsync();

        (await service.ValidateRefreshTokenAsync(live)).Should().NotBeNull();
        (await service.FindOwnerAsync(expired)).Should().BeNull();
    }
}
