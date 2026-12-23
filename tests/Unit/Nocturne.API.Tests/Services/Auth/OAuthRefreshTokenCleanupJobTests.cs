using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Auth;
using Nocturne.API.Tests.Services.Jobs;
using Nocturne.Core.Contracts.Jobs;

namespace Nocturne.API.Tests.Services.Auth;

[Trait("Category", "Unit")]
public class OAuthRefreshTokenCleanupJobTests
{
    [Fact]
    public async Task Prunes_the_runs_tenant_in_batches_until_one_comes_back_short_and_is_due_a_day_later()
    {
        var started = DateTimeOffset.UtcNow;
        var cutoff = started.UtcDateTime - TimeSpan.FromDays(30);
        var tenant = Guid.NewGuid();
        var tokens = new Mock<IOAuthTokenRepository>(MockBehavior.Strict);
        tokens.SetupSequence(t => t.DeleteExpiredRefreshTokensAsync(
                tenant, cutoff, RefreshTokenCleanupJob.BatchSize, It.IsAny<CancellationToken>()))
            .ReturnsAsync(RefreshTokenCleanupJob.BatchSize)
            .ReturnsAsync(3);
        await using var services = new ServiceCollection().AddSingleton(tokens.Object).BuildServiceProvider();

        var outcome = await new OAuthRefreshTokenCleanupJob(NullLogger<OAuthRefreshTokenCleanupJob>.Instance)
            .RunAsync(JobRuns.For(tenant, services, started), CancellationToken.None);

        outcome.Should().Be(JobOutcome.Resume(null, started + TimeSpan.FromHours(24)));
        tokens.Verify(
            t => t.DeleteExpiredRefreshTokensAsync(
                tenant, cutoff, RefreshTokenCleanupJob.BatchSize, It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }
}
