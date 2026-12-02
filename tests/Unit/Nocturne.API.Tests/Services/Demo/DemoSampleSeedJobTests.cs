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
/// <see cref="DemoSampleSeedJob"/> gives up a seed that failed <see cref="DemoClinic.SeedAttempts"/> runs instead of
/// purging and rewriting the tenant again.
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
    public async Task A_seed_that_failed_every_attempt_ends_with_an_error_and_touches_nothing()
    {
        var outcome = await RunAsync(DemoClinic.SeedAttempts);

        outcome.Should().Be(JobOutcome.Done);
        _logger.Errors.Should().ContainSingle().Which.Should().Contain("giving it up");
        _tenants.VerifyNoOtherCalls();
        _purge.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_seed_with_an_attempt_left_runs_again()
    {
        _tenants.Setup(t => t.GetAsync(Tenant.TenantId, It.IsAny<CancellationToken>())).ReturnsAsync((TenantRecord?)null);

        var outcome = await RunAsync(DemoClinic.SeedAttempts - 1);

        outcome.Should().Be(JobOutcome.Done);
        _tenants.Verify(t => t.GetAsync(Tenant.TenantId, It.IsAny<CancellationToken>()));
        _logger.Errors.Should().BeEmpty();
        _logger.Warnings.Should().ContainSingle().Which.Should().Contain("no longer a demo tenant");
    }
}
