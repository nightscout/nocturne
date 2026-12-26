using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;

namespace Nocturne.API.Tests.Services.BackgroundServices;

[Trait("Category", "Unit")]
public class StoredDoseMergeJobTests
{
    private static readonly TenantContext Tenant = new(Guid.CreateVersion7(), "t", "T", true, IsDemo: false);
    private static readonly DateTimeOffset Started = new(2026, 12, 25, 3, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ItRunsOncePerTenantInSlicesFromWhereEachStopped()
    {
        var from = new JobCursor(At: Started.AddYears(-1), Page: 0);
        var next = new JobCursor(At: Started.AddMonths(-6), Page: 1);
        var reconciler = new Mock<IDuplicateReconciler>();
        reconciler.Setup(r => r.MergeStoredDosesAsync(from, false, It.IsAny<CancellationToken>())).ReturnsAsync(next);
        reconciler.Setup(r => r.MergeStoredDosesAsync(next, true, It.IsAny<CancellationToken>())).ReturnsAsync((JobCursor?)null);
        await using var provider = new ServiceCollection().AddSingleton(reconciler.Object).BuildServiceProvider();
        var job = new StoredDoseMergeJob();

        Task<JobOutcome> RunAsync(JobCursor cursor, int attempt) =>
            job.RunAsync(new JobRun(Tenant, cursor, attempt, provider, Started), CancellationToken.None);

        (await RunAsync(from, 2)).Should().Be(JobOutcome.Resume(next, Started.AddMinutes(1)));
        (await RunAsync(next, 3)).Should().Be(JobOutcome.Done);
        (job.Name, job.Enrolment, job.MaxConcurrency).Should().Be((StoredDoseMergeJob.JobName, JobEnrolment.PerTenant, 1));
    }
}
