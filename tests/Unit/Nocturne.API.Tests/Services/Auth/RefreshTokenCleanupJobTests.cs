using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Auth;
using Nocturne.API.Tests.Services.Jobs;
using Nocturne.Core.Contracts.Jobs;

namespace Nocturne.API.Tests.Services.Auth;

[Trait("Category", "Unit")]
public class RefreshTokenCleanupJobTests
{
    private static readonly DateTimeOffset Started = DateTimeOffset.UtcNow;

    private readonly Mock<IFirstPartyTokenRepository> _tokens = new(MockBehavior.Strict);

    private async Task<JobOutcome> RunAsync(CancellationToken ct = default)
    {
        await using var services = new ServiceCollection().AddSingleton(_tokens.Object).BuildServiceProvider();
        return await new RefreshTokenCleanupJob(NullLogger<RefreshTokenCleanupJob>.Instance)
            .RunAsync(JobRuns.Platform(services, Started), ct);
    }

    [Fact]
    public async Task Prunes_in_batches_until_one_comes_back_short_and_is_due_a_day_later()
    {
        var cutoff = Started.UtcDateTime - TimeSpan.FromDays(30);
        _tokens.SetupSequence(t => t.PruneExpiredAsync(cutoff, RefreshTokenCleanupJob.BatchSize, It.IsAny<CancellationToken>()))
            .ReturnsAsync(RefreshTokenCleanupJob.BatchSize)
            .ReturnsAsync(RefreshTokenCleanupJob.BatchSize)
            .ReturnsAsync(3);
        _tokens.Setup(t => t.ClearExpiredClientDetailsAsync(cutoff, It.IsAny<CancellationToken>())).ReturnsAsync(1);

        (await RunAsync()).Should().Be(JobOutcome.Resume(null, Started + TimeSpan.FromHours(24)));

        _tokens.Verify(
            t => t.PruneExpiredAsync(cutoff, RefreshTokenCleanupJob.BatchSize, It.IsAny<CancellationToken>()),
            Times.Exactly(3));
        _tokens.Verify(t => t.ClearExpiredClientDetailsAsync(cutoff, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_cancelled_run_starts_no_further_batch()
    {
        using var stopping = new CancellationTokenSource();
        var pruned = 0;
        _tokens.Setup(t => t.PruneExpiredAsync(It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns((DateTime _, int batchSize, CancellationToken ct) =>
            {
                ct.ThrowIfCancellationRequested();
                pruned++;
                stopping.Cancel();
                return Task.FromResult(batchSize);
            });

        var run = () => RunAsync(stopping.Token);

        await run.Should().ThrowAsync<OperationCanceledException>();
        pruned.Should().Be(1);
    }
}
