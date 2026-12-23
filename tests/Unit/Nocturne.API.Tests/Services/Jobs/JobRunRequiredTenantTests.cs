using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Jobs;

[Trait("Category", "Unit")]
public class JobRunRequiredTenantTests
{
    private static readonly IServiceProvider Services = new ServiceCollection().BuildServiceProvider();

    [Fact]
    public void ARowWithATenantReadsAsThatTenant()
    {
        var tenantId = Guid.NewGuid();
        var run = JobRuns.For(tenantId, Services);

        run.RequiredTenant.Should().BeSameAs(run.Tenant);
        run.RequiredTenant.TenantId.Should().Be(tenantId);
    }

    [Fact]
    public void APlatformRowHasNoTenantToRequire()
    {
        var read = () => JobRuns.Platform(Services).RequiredTenant;

        read.Should().Throw<InvalidOperationException>().WithMessage("*platform row*");
    }
}
