using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Monitoring;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;

namespace Nocturne.API.Tests.Services.Monitoring;

[Trait("Category", "Unit")]
public sealed class TrackerAlertRuleBackfillJobTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task It_syncs_each_definition_out_of_step_and_comes_due_a_day_later()
    {
        var outOfStep = Guid.NewGuid();
        var sync = SyncWith([outOfStep]);

        var outcome = await RunAsync(sync.Object);

        sync.Verify(s => s.GetDefinitionsOutOfStepAsync(It.IsAny<CancellationToken>()), Times.Once);
        sync.Verify(s => s.SyncDefinitionAsync(outOfStep, It.IsAny<CancellationToken>()), Times.Once);
        sync.Verify(s => s.GetDeletedDefinitionsWithRulesAsync(It.IsAny<CancellationToken>()), Times.Once);
        sync.VerifyNoOtherCalls();
        outcome.Should().Be(JobOutcome.Resume(null, Now.AddDays(1)));
    }

    [Fact]
    public async Task A_definition_that_fails_leaves_the_rest_synced_and_fails_the_run()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var gone = Guid.NewGuid();
        var sync = SyncWith([first, second], gone);
        sync.Setup(s => s.SyncDefinitionAsync(first, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("rule write failed"));

        var act = () => RunAsync(sync.Object);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("rule write failed");
        sync.Verify(s => s.SyncDefinitionAsync(second, It.IsAny<CancellationToken>()), Times.Once);
        sync.Verify(s => s.DeleteRulesForDefinitionAsync(gone, It.IsAny<CancellationToken>()), Times.Once);
    }

    private static Mock<ITrackerAlertRuleSyncService> SyncWith(Guid[] outOfStep, params Guid[] deleted)
    {
        var sync = new Mock<ITrackerAlertRuleSyncService>();
        sync.Setup(s => s.GetDefinitionsOutOfStepAsync(It.IsAny<CancellationToken>())).ReturnsAsync(outOfStep);
        sync.Setup(s => s.GetDeletedDefinitionsWithRulesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(deleted);
        return sync;
    }

    private static async Task<JobOutcome> RunAsync(ITrackerAlertRuleSyncService sync)
    {
        await using var provider = new ServiceCollection().AddSingleton(sync).BuildServiceProvider();
        return await new TrackerAlertRuleBackfillJob(NullLogger<TrackerAlertRuleBackfillJob>.Instance).RunAsync(
            new JobRun(new TenantContext(Guid.NewGuid(), "t", "T", true, IsDemo: false), null, 0, provider, Now),
            CancellationToken.None);
    }
}
