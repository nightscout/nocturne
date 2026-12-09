using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.V4;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4;
using Xunit;

namespace Nocturne.API.Tests.Services.V4;

public class RepairBatchCorrelationIdsJobTests
{
    [Fact]
    public async Task It_repairs_the_tenant_it_runs_for_and_is_done_in_one_run()
    {
        var repair = new Mock<ICorrelationIdRepair>();
        repair.Setup(r => r.RepairAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CorrelationIdRepairResult(2, 5, 1, 0, 0));
        var services = new ServiceCollection().AddSingleton(repair.Object).BuildServiceProvider();
        var job = new RepairBatchCorrelationIdsJob(NullLogger<RepairBatchCorrelationIdsJob>.Instance);

        var outcome = await job.RunAsync(
            new JobRun(new TenantContext(Guid.NewGuid(), "t", "T", true, IsDemo: false), null, 0, services, DateTimeOffset.UnixEpoch),
            CancellationToken.None);

        outcome.Should().Be(JobOutcome.Done);
        job.Enrolment.Should().Be(JobEnrolment.OnRequest);
        repair.Verify(r => r.RepairAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void Page_results_add_up()
    {
        var sum = new CorrelationIdRepairResult(1, 2, 3, 4, 5) + new CorrelationIdRepairResult(10, 20, 30, 40, 50);

        sum.Should().Be(new CorrelationIdRepairResult(11, 22, 33, 44, 55));
    }
}
