using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Jobs;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

[Collection(ApiIntegrationShards.Six)]
[Trait("Category", "Integration")]
public class AlarmReraiseMoveJobRegistrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    [Fact]
    public void The_job_is_registered_for_every_tenant() =>
        Fixture.Services.GetServices<IScheduledJob>().Should().ContainSingle(j => j.Name == AlarmReraiseMoveJob.JobName)
            .Which.Enrolment.Should().Be(JobEnrolment.PerTenant);
}
