using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Caching;
using Nocturne.API.Services.V4;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4;
using Xunit;

namespace Nocturne.API.Tests.Services.V4;

[Trait("Category", "Unit")]
public class RepairDoubledMealsJobTests
{
    private static readonly DateTime Lunch = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Dinner = Lunch.AddHours(6);

    private readonly TenantContext _tenant = new(Guid.CreateVersion7(), "site", "Site", true, false);
    private readonly Mock<IJobLedger> _ledger = new();
    private readonly Mock<IDoubledMealRepair> _repair = new();
    private readonly Mock<IRecordChangePublisher> _publisher = new();
    private readonly Mock<ITenantCache> _cache = new();

    public RepairDoubledMealsJobTests()
    {
        _repair.Setup(r => r.FindMomentsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([Lunch, Dinner]);
        _repair.Setup(r => r.RepairAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DoubledMealRepairResult(0, 0));
    }

    [Fact]
    public async Task A_run_that_stops_after_a_delete_still_tells_the_caches()
    {
        _repair.Setup(r => r.RepairAsync(Lunch, It.IsAny<CancellationToken>())).ReturnsAsync(new DoubledMealRepairResult(1, 1));
        _repair.Setup(r => r.RepairAsync(Dinner, It.IsAny<CancellationToken>())).ThrowsAsync(new TimeoutException());

        await FluentActions.Awaiting(() => RunAsync()).Should().ThrowAsync<TimeoutException>();

        VerifyTold(Times.Once());
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    public async Task A_run_that_deletes_nothing_tells_the_caches_only_after_one_that_failed(int attempts, bool told)
    {
        (await RunAsync(attempts)).Should().Be(JobOutcome.Done);

        VerifyTold(told ? Times.Once() : Times.Never());
    }

    [Fact]
    public async Task It_waits_while_the_correlation_ids_of_the_site_are_still_to_be_repaired()
    {
        _ledger.Setup(l => l.IsPendingAsync("repair-batch-correlation-ids", _tenant.TenantId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        (await RunAsync()).Should().BeOfType<JobOutcome.Resumed>().Which.NextDueAt.Should().BeAfter(Lunch);

        _repair.VerifyNoOtherCalls();
    }

    private void VerifyTold(Times times)
    {
        _publisher.Verify(p => p.PublishAsync(It.IsAny<RecordsChanged>(), CancellationToken.None), times);
        _cache.Verify(c => c.RemoveFamilyAsync(TenantCacheFamily.Statistics, CancellationToken.None), times);
    }

    private async Task<JobOutcome> RunAsync(int attempts = 0)
    {
        await using var services = new ServiceCollection()
            .AddSingleton(_ledger.Object).AddSingleton(_repair.Object).AddSingleton(_publisher.Object).AddSingleton(_cache.Object)
            .BuildServiceProvider();
        return await new RepairDoubledMealsJob(NullLogger<RepairDoubledMealsJob>.Instance)
            .RunAsync(new JobRun(_tenant, null, attempts, services, Lunch), CancellationToken.None);
    }
}
