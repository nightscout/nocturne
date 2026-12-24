using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;

namespace Nocturne.API.Tests.Services.BackgroundServices;

[Trait("Category", "Unit")]
public class HiddenDoseSplitJobTests
{
    private static readonly DateTimeOffset Started = new(2026, 12, 25, 3, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_slice_that_stops_short_is_due_again_at_once_from_where_it_stopped()
    {
        var from = new JobCursor(Id: Guid.CreateVersion7(), Page: 1);
        var next = new JobCursor(Id: Guid.CreateVersion7(), Page: 2);

        (await RunAsync(from, next)).Should().Be(JobOutcome.Resume(next, Started));
    }

    [Fact]
    public async Task A_slice_that_walks_to_the_end_finishes_the_job() =>
        (await RunAsync(null, null)).Should().Be(JobOutcome.Done);

    [Fact]
    public void It_runs_once_per_tenant_one_slice_at_a_time()
    {
        var job = new HiddenDoseSplitJob();

        job.Enrolment.Should().Be(JobEnrolment.PerTenant);
        job.MaxConcurrency.Should().Be(1);
        job.Name.Should().Be(HiddenDoseSplitJob.JobName);
    }

    private static async Task<JobOutcome> RunAsync(JobCursor? from, JobCursor? next)
    {
        var reconciler = new Mock<IDuplicateReconciler>(MockBehavior.Strict);
        reconciler.Setup(r => r.SplitHiddenDosesAsync(from, It.IsAny<CancellationToken>())).ReturnsAsync(next);
        await using var provider = new ServiceCollection().AddSingleton(reconciler.Object).BuildServiceProvider();
        return await new HiddenDoseSplitJob().RunAsync(
            new JobRun(new TenantContext(Guid.CreateVersion7(), "t", "T", true, IsDemo: false), from, 0, provider, Started),
            CancellationToken.None);
    }
}
