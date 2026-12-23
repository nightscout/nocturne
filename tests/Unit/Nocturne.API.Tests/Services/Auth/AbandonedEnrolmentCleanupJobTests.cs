using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Auth;
using Nocturne.API.Tests.Services.Jobs;
using Nocturne.Core.Contracts.Jobs;

namespace Nocturne.API.Tests.Services.Auth;

[Trait("Category", "Unit")]
public class AbandonedEnrolmentCleanupJobTests
{
    [Fact]
    public async Task A_run_removes_what_is_a_day_old_and_is_due_again_a_day_later()
    {
        var subjects = new Mock<ISubjectRepository>();
        await using var services = new ServiceCollection().AddSingleton(subjects.Object).BuildServiceProvider();
        var run = JobRuns.Platform(services);

        var outcome = await new AbandonedEnrolmentCleanupJob(NullLogger<AbandonedEnrolmentCleanupJob>.Instance)
            .RunAsync(run, CancellationToken.None);

        subjects.Verify(s => s.DeleteAbandonedEnrolmentsAsync(
            run.StartedAt.UtcDateTime.AddHours(-24), AbandonedEnrolmentCleanupJob.BatchSize, It.IsAny<CancellationToken>()), Times.Once);
        outcome.Should().Be(JobOutcome.Resume(null, run.StartedAt.AddHours(24)));
    }
}
