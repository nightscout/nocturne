using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.Platform;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Jobs;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// The notices that tell platform admins of a condition of the server are sent only by their jobs,
/// so a job left out of the registrations sends nothing and nothing else reports it.
/// </summary>
[Collection(ApiIntegrationShards.Five)]
[Trait("Category", "Integration")]
public class PlatformNoticeJobRegistrationIntegrationTests : ApiIntegrationTestBase
{
    public PlatformNoticeJobRegistrationIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    [Theory]
    [InlineData(KeyRingNoticeJob.JobName)]
    [InlineData(LowDiskNoticeJob.JobName)]
    public void The_job_that_sends_the_notice_is_registered(string job) =>
        Fixture.Services.GetServices<IScheduledJob>().Should().ContainSingle(j => j.Name == job);
}
