using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;

namespace Nocturne.API.Tests.Services.BackgroundServices;

[Trait("Category", "Unit")]
public class SensorSessionCleanupJobTests
{
    [Fact]
    public async Task A_run_cleans_up_once_and_never_comes_due_again()
    {
        var inference = new Mock<ISensorSessionInferenceService>();
        inference.Setup(i => i.CleanUpAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new SensorSessionCleanup(2, 1));
        await using var services = new ServiceCollection().AddSingleton(inference.Object).BuildServiceProvider();
        var tenant = new TenantContext(Guid.CreateVersion7(), "t", "T", IsActive: true, IsDemo: false);

        var outcome = await new SensorSessionCleanupJob(NullLogger<SensorSessionCleanupJob>.Instance)
            .RunAsync(new JobRun(tenant, null, 0, services, DateTimeOffset.UnixEpoch), CancellationToken.None);

        outcome.Should().Be(JobOutcome.Done);
        inference.Verify(i => i.CleanUpAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void It_enrols_every_tenant_under_a_name_of_its_own()
    {
        var job = new SensorSessionCleanupJob(NullLogger<SensorSessionCleanupJob>.Instance);

        job.Enrolment.Should().Be(JobEnrolment.PerTenant);
        job.Name.Should().Be("sensor-session-inference-cleanup");
    }

    [Fact]
    public void It_spreads_the_first_runs_and_leaves_inactive_tenants_unclaimed()
    {
        var job = new SensorSessionCleanupJob(NullLogger<SensorSessionCleanupJob>.Instance);

        job.Spread.Should().Be(TimeSpan.FromHours(1));
        job.SkipsInactiveTenants.Should().BeTrue();
    }
}
