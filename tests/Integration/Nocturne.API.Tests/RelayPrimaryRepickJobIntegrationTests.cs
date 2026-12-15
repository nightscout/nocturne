using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Jobs;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// The relay primary repick runs once for every tenant, so it is registered as a per-tenant job.
/// </summary>
[Collection(ApiIntegrationShards.Five)]
[Trait("Category", "Integration")]
public class RelayPrimaryRepickJobIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    [Fact]
    public void The_repick_is_registered_as_a_per_tenant_job() =>
        Fixture.Services.GetServices<IScheduledJob>().Should().ContainSingle(j => j.Name == RelayPrimaryRepickJob.JobName)
            .Which.Enrolment.Should().Be(JobEnrolment.PerTenant);
}
