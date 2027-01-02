using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Jobs;
using Nocturne.API.Services.V4;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;

namespace Nocturne.API.Tests.Services.V4;

/// <summary>
/// Where the job's first run starts the rebuild, when it waits for the other rebuilds, and what the runs after it
/// hand the rebuild, with the store, the folds and the ledger faked.
/// </summary>
[Trait("Category", "Unit")]
public class RefoldOverlappingPumpSuspensionsJobTests
{
    private static readonly TenantContext Tenant = new(Guid.CreateVersion7(), "t", "T", true, IsDemo: false);
    private static readonly DateTime Now = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Start = Now.AddHours(-6).AddSeconds(30);
    private static readonly DateTime From = Now.AddHours(-7);
    private static readonly int FromMinute = PumpModeSpanRefold.WholeMinutes(From);

    private readonly Mock<IStateSpanRepository> _store = new();
    private readonly Mock<IDeviceStatusService> _statuses = new();
    private readonly Mock<ITreatmentService> _treatments = new();
    private readonly Mock<IJobLedger> _ledger = new();

    public RefoldOverlappingPumpSuspensionsJobTests()
    {
        _store.Setup(s => s.GetPumpModeWindowStartAsync(It.IsAny<DateTime>(), PumpFoldSpans.Suspensions, It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime from, PumpFoldSpans _, CancellationToken _) => from > From ? From : from);
        _statuses.Setup(d => d.PumpSuspensionWindowStartAsync(It.IsAny<DateTime>(), DateTime.MaxValue, It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime from, DateTime _, CancellationToken _) => from);
        StoredInputs(1);
    }

    [Fact]
    public void The_job_rebuilds_in_the_group_of_the_backfills() =>
        new RefoldOverlappingPumpSuspensionsJob(NullLogger<RefoldOverlappingPumpSuspensionsJob>.Instance)
            .Should().BeEquivalentTo(new
            {
                Name = "refold-overlapping-pump-suspensions",
                Enrolment = JobEnrolment.PerTenant,
                BackfillJobs.MaxConcurrency,
                BackfillJobs.ConcurrencyGroup,
            });

    [Fact]
    public async Task With_no_overlap_the_job_is_done_and_resets_nothing()
    {
        (await RunAsync(cursor: null)).Should().Be(JobOutcome.Done);

        _store.Verify(s => s.ResetPumpModeSpansAsync(It.IsAny<DateTime>(), It.IsAny<WriteOrigin>(), It.IsAny<PumpFoldSpans>(), It.IsAny<CancellationToken>()), Times.Never);
        _store.Verify(s => s.GetPumpModeWindowStartAsync(It.IsAny<DateTime>(), It.IsAny<PumpFoldSpans>(), It.IsAny<CancellationToken>()), Times.Never);
        _ledger.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task An_overlap_resumes_from_the_minute_of_the_window_start()
    {
        OverlapAt(Start);

        (await RunAsync(cursor: null)).Should().Be(JobOutcome.Resume(new JobCursor(Page: FromMinute), Now));

        _store.Verify(s => s.GetPumpModeWindowStartAsync(Start, PumpFoldSpans.Suspensions, It.IsAny<CancellationToken>()));
        _store.Verify(s => s.ResetPumpModeSpansAsync(It.IsAny<DateTime>(), It.IsAny<WriteOrigin>(), It.IsAny<PumpFoldSpans>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task The_window_start_is_held_to_the_minute()
    {
        OverlapAt(Start);
        _store.Setup(s => s.GetPumpModeWindowStartAsync(It.IsAny<DateTime>(), PumpFoldSpans.Suspensions, It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime from, PumpFoldSpans _, CancellationToken _) => from);

        (await RunAsync(cursor: null)).Should().Be(
            JobOutcome.Resume(new JobCursor(Page: PumpModeSpanRefold.WholeMinutes(Start)), Now));
    }

    [Theory]
    [InlineData(RefoldCutShortPumpModeSpansJob.JobName)]
    [InlineData(RefoldCareLinkPumpClockSpansJob.JobName)]
    public async Task While_another_rebuild_has_still_to_run_the_job_waits_and_finds_no_window(string other)
    {
        OverlapAt(Start);
        _ledger.Setup(l => l.IsPendingAsync(other, Tenant.TenantId, It.IsAny<CancellationToken>())).ReturnsAsync(true);

        (await RunAsync(cursor: null)).Should().Be(JobOutcome.Resume(null, new DateTimeOffset(Now) + PumpModeSpanRefold.PendingRecheck));

        _store.Verify(s => s.GetPumpModeWindowStartAsync(It.IsAny<DateTime>(), It.IsAny<PumpFoldSpans>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task With_neither_rebuild_still_to_run_the_job_asks_after_both_and_starts()
    {
        OverlapAt(Start);

        (await RunAsync(cursor: null)).Should().Be(JobOutcome.Resume(new JobCursor(Page: FromMinute), Now));

        _ledger.Verify(l => l.IsPendingAsync(RefoldCutShortPumpModeSpansJob.JobName, Tenant.TenantId, It.IsAny<CancellationToken>()));
        _ledger.Verify(l => l.IsPendingAsync(RefoldCareLinkPumpClockSpansJob.JobName, Tenant.TenantId, It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task A_cursor_with_nothing_folded_resets_the_suspensions_of_its_window()
    {
        (await RunAsync(new JobCursor(Page: FromMinute))).Should().Be(
            JobOutcome.Resume(new JobCursor(At: PumpModeSpanRefold.ResetDone, Page: FromMinute), Now));

        _store.Verify(s => s.ResetPumpModeSpansAsync(From, WriteOrigin.Backfill, PumpFoldSpans.Suspensions, It.IsAny<CancellationToken>()));
        _store.Verify(s => s.GetFirstOverlappingPumpSuspensionAsync(It.IsAny<CancellationToken>()), Times.Never);
        _ledger.VerifyNoOtherCalls();
    }

    /// <summary>The ends kept are where the deleted rows ended: no clock the spans start at was corrected.</summary>
    [Fact]
    public async Task A_cursor_after_the_reset_folds_the_window_and_keeps_the_ends_where_they_were()
    {
        StoredInputs(0);

        (await RunAsync(new JobCursor(At: PumpModeSpanRefold.ResetDone, Page: FromMinute))).Should().Be(JobOutcome.Done);

        _store.Verify(s => s.KeepPumpModeSpanEndsAsync(From, WriteOrigin.Backfill, PumpFoldSpans.Suspensions, false, It.IsAny<CancellationToken>()));
        _store.Verify(s => s.KeepPumpModeSpanEndsAsync(It.IsAny<DateTime>(), It.IsAny<WriteOrigin>(), It.IsAny<PumpFoldSpans>(), true, It.IsAny<CancellationToken>()), Times.Never);
    }

    private void OverlapAt(DateTime start) =>
        _store.Setup(s => s.GetFirstOverlappingPumpSuspensionAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OverlappingPumpSuspension(Guid.CreateVersion7(), start));

    private void StoredInputs(int count)
    {
        IReadOnlyList<StoredArrival> inputs =
            [.. Enumerable.Range(0, count).Select(_ => new StoredArrival(Guid.CreateVersion7(), Start, Start, "s"))];
        _statuses.Setup(d => d.GetPumpSuspensionInputsAsync(It.IsAny<DateTime>(), It.IsAny<DateTime?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(inputs);
        _treatments.Setup(d => d.GetPumpSuspensionInputsAsync(It.IsAny<DateTime>(), It.IsAny<DateTime?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
    }

    private async Task<JobOutcome> RunAsync(JobCursor? cursor)
    {
        await using var provider = new ServiceCollection()
            .AddSingleton(_store.Object)
            .AddSingleton(_statuses.Object)
            .AddSingleton(_treatments.Object)
            .AddSingleton(_ledger.Object)
            .BuildServiceProvider();
        return await new RefoldOverlappingPumpSuspensionsJob(NullLogger<RefoldOverlappingPumpSuspensionsJob>.Instance)
            .RunAsync(new JobRun(Tenant, cursor, 0, provider, new DateTimeOffset(Now)), CancellationToken.None);
    }
}
