using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Jobs;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// The one-time repairs of stored duplicate groups run once for every tenant, so each is registered as a per-tenant job.
/// </summary>
[Collection(ApiIntegrationShards.Five)]
[Trait("Category", "Integration")]
public class DuplicateGroupRepairJobIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    [Theory]
    [InlineData(RelayPrimaryRepickJob.JobName)]
    [InlineData(HiddenDoseSplitJob.JobName)]
    public void The_repair_is_registered_as_a_per_tenant_job(string job) =>
        Fixture.Services.GetServices<IScheduledJob>().Should().ContainSingle(j => j.Name == job)
            .Which.Enrolment.Should().Be(JobEnrolment.PerTenant);
}
