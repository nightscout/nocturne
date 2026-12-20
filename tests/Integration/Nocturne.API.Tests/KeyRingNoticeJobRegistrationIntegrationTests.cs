using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.Platform;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Jobs;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// The notice that tells platform admins the key ring is stored unencrypted is sent only by its job,
/// so a job left out of the registrations sends nothing and nothing else reports it.
/// </summary>
[Collection(ApiIntegrationShards.Five)]
[Trait("Category", "Integration")]
public class KeyRingNoticeJobRegistrationIntegrationTests : ApiIntegrationTestBase
{
    public KeyRingNoticeJobRegistrationIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    [Fact]
    public void The_job_that_sends_the_notice_is_registered() =>
        Fixture.Services.GetServices<IScheduledJob>().Should().ContainSingle(j => j.Name == KeyRingNoticeJob.JobName);
}
