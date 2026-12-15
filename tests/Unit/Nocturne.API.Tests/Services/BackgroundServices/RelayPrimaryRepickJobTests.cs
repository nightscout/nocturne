using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.BackgroundServices;

[Trait("Category", "Unit")]
public class RelayPrimaryRepickJobTests
{
    private static readonly TenantContext Tenant = new(Guid.CreateVersion7(), "t", "T", true, IsDemo: false);
    private static readonly DateTimeOffset Started = new(2026, 12, 8, 3, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_slice_that_stops_short_is_due_again_at_once_from_where_it_stopped()
    {
        var from = new JobCursor(Id: Guid.CreateVersion7(), Page: 1);
        var next = new JobCursor(Id: Guid.CreateVersion7(), Page: 2);
        var reconciler = new Mock<IDuplicateReconciler>();
        reconciler.Setup(r => r.RepickRelayPrimariesAsync(from, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RelayPrimaryRepickSlice(next, []));

        var outcome = await RunAsync(reconciler.Object, new Mock<IRecordChangePublisher>(MockBehavior.Strict).Object, from);

        outcome.Should().Be(JobOutcome.Resume(next, Started));
    }

    [Fact]
    public async Task A_slice_that_walks_to_the_end_finishes_the_job()
    {
        var reconciler = new Mock<IDuplicateReconciler>();
        reconciler.Setup(r => r.RepickRelayPrimariesAsync(null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RelayPrimaryRepickSlice(null, []));

        (await RunAsync(reconciler.Object, new Mock<IRecordChangePublisher>(MockBehavior.Strict).Object, null))
            .Should().Be(JobOutcome.Done);
    }

    /// <summary>
    /// A move announces its types and no record, so the cached v1 reads that still serve the relay's copy
    /// are dropped and no client is sent anything. A slice that moved nothing announces nothing, which the
    /// strict mocks above pin.
    /// </summary>
    [Fact]
    public async Task A_slice_that_moved_groups_announces_their_types_with_no_record()
    {
        var reconciler = new Mock<IDuplicateReconciler>();
        reconciler.Setup(r => r.RepickRelayPrimariesAsync(null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RelayPrimaryRepickSlice(null, [typeof(SensorGlucose), typeof(Bolus)]));
        var changes = new Mock<IRecordChangePublisher>();
        RecordsChanged? published = null;
        changes.Setup(c => c.PublishAsync(It.IsAny<RecordsChanged>(), It.IsAny<CancellationToken>()))
            .Callback<RecordsChanged, CancellationToken>((batch, _) => published = batch)
            .Returns(Task.CompletedTask);

        await RunAsync(reconciler.Object, changes.Object, null);

        changes.Verify(c => c.PublishAsync(It.IsAny<RecordsChanged>(), It.IsAny<CancellationToken>()), Times.Once);
        published!.Changes.Select(c => c.RecordType).Should().Equal(typeof(SensorGlucose), typeof(Bolus));
        published.Changes.Should().OnlyContain(c => c.Origin == WriteOrigin.Backfill
            && c.Created.Count == 0 && c.Updated.Count == 0 && c.Deleted.Count == 0);
    }

    [Fact]
    public void It_runs_once_per_tenant_one_slice_at_a_time()
    {
        var job = new RelayPrimaryRepickJob();

        job.Enrolment.Should().Be(JobEnrolment.PerTenant);
        job.MaxConcurrency.Should().Be(1);
        job.Name.Should().Be(RelayPrimaryRepickJob.JobName);
    }

    private static async Task<JobOutcome> RunAsync(
        IDuplicateReconciler reconciler, IRecordChangePublisher changes, JobCursor? cursor)
    {
        await using var provider = new ServiceCollection()
            .AddSingleton(reconciler)
            .AddSingleton(changes)
            .BuildServiceProvider();
        return await new RelayPrimaryRepickJob().RunAsync(
            new JobRun(Tenant, cursor, 0, provider, Started), CancellationToken.None);
    }
}
