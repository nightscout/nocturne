using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.Demo;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Demo;
using Nocturne.Core.Models.Identity;
using Nocturne.Tests.Shared.Logging;

namespace Nocturne.API.Tests.Services.Demo;

/// <summary>
/// <see cref="DemoSampleSeedJob"/> leaves giving a seed up to the scheduler, after <see cref="DemoClinic.SeedAttempts"/>
/// failed runs, so a seed requested again after that runs.
/// </summary>
[Trait("Category", "Unit")]
public class DemoSampleSeedJobTests
{
    private static readonly TenantContext Tenant = new(Guid.Parse("00000000-0000-0000-0000-0000000000de"), "demo", "Demo", true, true);

    private readonly Mock<ITenantRepository> _tenants = new(MockBehavior.Strict);
    private readonly Mock<IDemoDataPurge> _purge = new(MockBehavior.Strict);
    private readonly ListLogger<DemoSampleSeedJob> _logger = new();

    private Task<JobOutcome> RunAsync(int attempts)
    {
        var services = new ServiceCollection()
            .AddSingleton(_tenants.Object)
            .AddSingleton(_purge.Object)
            .BuildServiceProvider();
        return new DemoSampleSeedJob(_logger).RunAsync(
            new JobRun(Tenant, null, attempts, services, DateTimeOffset.UtcNow), CancellationToken.None);
    }

    [Fact]
    public void The_job_gives_a_seed_up_after_as_many_failures_as_the_demo_service_waits_through()
    {
        IScheduledJob job = new DemoSampleSeedJob(_logger);

        job.MaxAttempts.Should().Be(DemoClinic.SeedAttempts);
    }

    [Fact]
    public void At_most_two_seeds_run_at_once()
    {
        IScheduledJob job = new DemoSampleSeedJob(_logger);

        job.MaxConcurrency.Should().Be(2, "a clinic reset seeding every person leaves the other slots to the other jobs");
    }

    [Fact]
    public async Task A_seed_requested_again_after_it_was_given_up_runs()
    {
        _tenants.Setup(t => t.GetAsync(Tenant.TenantId, It.IsAny<CancellationToken>())).ReturnsAsync((TenantRecord?)null);

        var outcome = await RunAsync(DemoClinic.SeedAttempts);

        outcome.Should().Be(JobOutcome.Done);
        _tenants.Verify(t => t.GetAsync(Tenant.TenantId, It.IsAny<CancellationToken>()));
        _logger.Errors.Should().BeEmpty();
        _logger.Warnings.Should().ContainSingle().Which.Should().Contain("no longer a demo tenant");
    }
}
