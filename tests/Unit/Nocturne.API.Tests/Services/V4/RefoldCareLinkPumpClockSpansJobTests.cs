using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.V4;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.V4;

/// <summary>
/// Where the job finds its window, when it waits for the cut-short rebuild, how it pages the clock
/// corrections and which spans its rebuild resets and carries, with the stores and the folds faked.
/// </summary>
[Trait("Category", "Unit")]
public class RefoldCareLinkPumpClockSpansJobTests
{
    private static readonly TenantContext Tenant = new(Guid.CreateVersion7(), "t", "T", true, IsDemo: false);
    private static readonly DateTime Now = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime First = new(2026, 7, 1, 17, 59, 0, 418, DateTimeKind.Utc);
    private static readonly int FromMinute = Minute(new DateTime(2026, 7, 1, 9, 0, 0, DateTimeKind.Utc));

    private readonly Mock<IPumpSnapshotRepository> _snapshots = new();
    private readonly Mock<IJobLedger> _ledger = new();
    private readonly Mock<IStateSpanRepository> _store = new();
    private readonly Mock<IDeviceStatusService> _statuses = new();
    private readonly Mock<ITreatmentService> _treatments = new();
    private readonly List<string> _calls = [];
    private DateTime? _windowFrom;

    public RefoldCareLinkPumpClockSpansJobTests()
    {
        Clocks();
        _store.Setup(s => s.GetPumpSuspensionWindowStartAsync(It.IsAny<DateTime>(), It.IsAny<PumpFoldSpans>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime from, PumpFoldSpans spans, CancellationToken _) =>
            {
                _calls.Add($"window {spans}");
                _windowFrom ??= from;
                return from;
            });
        _statuses.Setup(d => d.PumpSuspensionWindowStartAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime from, DateTime _, CancellationToken _) => from);
        _store.Setup(s => s.ResetPumpSuspensionsAsync(It.IsAny<DateTime>(), It.IsAny<PumpFoldSpans>(), It.IsAny<CancellationToken>()))
            .Callback((DateTime from, PumpFoldSpans spans, CancellationToken _) => _calls.Add($"reset {from:HH:mm} {spans}"))
            .ReturnsAsync(0);
        _store.Setup(s => s.CarryPumpSuspensionsAsync(It.IsAny<IReadOnlyDictionary<string, DateTime>>(), It.IsAny<PumpFoldSpans>(), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyDictionary<string, DateTime> opened, PumpFoldSpans spans, CancellationToken _) =>
                _calls.Add($"carry {string.Join(",", opened.Keys.Order(StringComparer.Ordinal))} {spans}"))
            .ReturnsAsync(0);
        _store.Setup(s => s.KeepPumpSuspensionEndsAsync(It.IsAny<DateTime>(), It.IsAny<PumpFoldSpans>(), It.IsAny<CancellationToken>()))
            .Callback((DateTime from, PumpFoldSpans spans, CancellationToken _) => _calls.Add($"ends {from:HH:mm} {spans}"))
            .ReturnsAsync(0);
        _statuses.Setup(d => d.ReplayPumpModesAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<Guid> ids, CancellationToken _) =>
            {
                _calls.Add("statuses");
                return new Dictionary<string, DateTime>();
            });
        _statuses.Setup(d => d.GetPumpSuspensionInputsAsync(It.IsAny<DateTime>(), It.IsAny<DateTime?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _treatments.Setup(d => d.GetPumpSuspensionInputsAsync(It.IsAny<DateTime>(), It.IsAny<DateTime?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
    }

    [Fact]
    public async Task With_no_misdated_clock_the_job_is_done_without_asking_the_ledger()
    {
        Clocks((First, "2026-07-01T19:59:00.418+02:00"), (First.AddMinutes(5), "2026-07-01T18:04:00.418Z"));

        (await RunAsync(cursor: null)).Should().Be(JobOutcome.Done);

        _ledger.VerifyNoOtherCalls();
        _calls.Should().BeEmpty();
    }

    [Fact]
    public async Task While_the_cut_short_rebuild_has_still_to_run_the_job_waits_and_finds_no_window()
    {
        Clocks((First, "2026-07-01T19:59:00.418-00:00"));
        Pending(true);

        (await RunAsync(cursor: null)).Should().Be(
            JobOutcome.Resume(null, new DateTimeOffset(Now) + RefoldCareLinkPumpClockSpansJob.CutShortRecheck));

        _calls.Should().BeEmpty();
    }

    /// <summary>
    /// A pump behind UTC dated its spans before the snapshot, so the window starts that far back, and an hour
    /// more for a change of offset, and takes the loop-mode spans as well as the suspensions.
    /// </summary>
    [Fact]
    public async Task The_window_of_a_pump_behind_utc_starts_where_its_misdated_spans_can_start()
    {
        Clocks((First.AddDays(-1), "2026-06-30T17:59:00.418Z"), (First, "2026-07-01T10:59:00.418-00:00"));
        Pending(false);

        var outcome = await RunAsync(cursor: null);

        outcome.Should().Be(JobOutcome.Resume(new JobCursor(Id: Guid.Empty, Page: Minute(First.AddHours(-8))), Now));
        _calls.Should().Equal($"window {PumpFoldSpans.SuspensionsAndLoopModes}");
        _windowFrom.Should().Be(new DateTime(2026, 7, 1, 9, 59, 0, DateTimeKind.Utc));
    }

    [Fact]
    public async Task The_window_of_a_pump_ahead_of_utc_starts_an_hour_before_its_first_misdated_snapshot()
    {
        Clocks((First, "2026-07-01T19:59:00.418"));
        Pending(false);

        var outcome = await RunAsync(cursor: null);

        outcome.Should().Be(JobOutcome.Resume(new JobCursor(Id: Guid.Empty, Page: Minute(First.AddHours(-1))), Now));
    }

    [Fact]
    public async Task A_correction_run_pages_the_clocks_by_row_id_and_resumes_after_the_last_read()
    {
        var after = Guid.CreateVersion7();
        var last = Guid.CreateVersion7();
        Corrects(after, last);

        var outcome = await RunAsync(new JobCursor(Id: after, Page: FromMinute), clocksPerRun: 3);

        outcome.Should().Be(JobOutcome.Resume(new JobCursor(Id: last, Page: FromMinute), Now));
        _snapshots.Verify(s => s.CorrectClocksAsync(
            DataSources.CareLinkConnector, after, 3, It.IsAny<Func<PumpSnapshot, PumpSnapshot?>>(), It.IsAny<CancellationToken>()));
        _calls.Should().BeEmpty("the spans are rebuilt once every clock is corrected");
    }

    [Fact]
    public async Task The_last_correction_page_leaves_the_window_to_be_reset()
    {
        var after = Guid.CreateVersion7();
        Corrects(after, null);

        (await RunAsync(new JobCursor(Id: after, Page: FromMinute)))
            .Should().Be(JobOutcome.Resume(new JobCursor(Page: FromMinute), Now));
    }

    [Fact]
    public async Task The_reset_takes_the_loop_mode_spans_as_well_as_the_suspensions()
    {
        Inputs(Record(arrived: 1));

        (await RunAsync(new JobCursor(Page: FromMinute)))
            .Should().Be(JobOutcome.Resume(new JobCursor(At: PumpModeSpanRefold.ResetDone, Page: FromMinute), Now));

        _calls.Should().Equal($"reset 09:00 {PumpFoldSpans.SuspensionsAndLoopModes}");
    }

    /// <summary>A retried fold carries both spans a snapshot can open, its suspension and its loop mode.</summary>
    [Fact]
    public async Task A_retried_fold_carries_the_loop_mode_key_of_each_snapshot_too()
    {
        var record = Record(arrived: 1);
        Inputs(record);

        (await RunAsync(new JobCursor(At: PumpModeSpanRefold.ResetDone, Page: FromMinute), attempts: 1))
            .Should().Be(JobOutcome.Done);

        var keys = string.Join(",", new[] { PumpSuspensionSpanKeys.OfStatus(record.Id), PumpModeSpanKeys.Of(record.Id) }
            .Order(StringComparer.Ordinal));
        _calls.Should().Equal(
            "statuses",
            $"carry {keys} {PumpFoldSpans.SuspensionsAndLoopModes}",
            $"ends 09:00 {PumpFoldSpans.SuspensionsAndLoopModes}");
    }

    private static int Minute(DateTime at) =>
        (int)((at.AddTicks(-(at.Ticks % TimeSpan.TicksPerMinute)) - DateTime.UnixEpoch).Ticks / TimeSpan.TicksPerMinute);

    private static StoredArrival Record(int arrived) =>
        new(Guid.CreateVersion7(), First.AddMinutes(arrived), First, "s");

    private void Inputs(params StoredArrival[] records) =>
        _statuses.Setup(d => d.GetPumpSuspensionInputsAsync(It.IsAny<DateTime>(), It.IsAny<DateTime?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime _, DateTime? after, int _, CancellationToken _) =>
                [.. records.Where(r => after is null || r.ArrivedAt > after)]);

    private void Pending(bool pending) =>
        _ledger.Setup(l => l.IsPendingAsync(RefoldCutShortPumpModeSpansJob.JobName, Tenant.TenantId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(pending);

    private void Corrects(Guid after, Guid? last) =>
        _snapshots.Setup(s => s.CorrectClocksAsync(
                DataSources.CareLinkConnector, after, It.IsAny<int>(), It.IsAny<Func<PumpSnapshot, PumpSnapshot?>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((last, 2));

    /// <summary>The stored CareLink clocks, each with its snapshot's date, read oldest first as the store reads them.</summary>
    private void Clocks(params (DateTime At, string Clock)[] clocks) =>
        _snapshots.Setup(s => s.FindFirstByClockAsync(
                DataSources.CareLinkConnector, It.IsAny<Func<DateTime, string, bool>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, Func<DateTime, string, bool> matches, CancellationToken _) =>
            {
                foreach (var (at, clock) in clocks.OrderBy(c => c.At))
                {
                    if (matches(at, clock))
                        return (DateTime?)at;
                }

                return null;
            });

    private async Task<JobOutcome> RunAsync(JobCursor? cursor, int clocksPerRun = RefoldCareLinkPumpClockSpansJob.ClocksPerRun, int attempts = 0)
    {
        await using var provider = new ServiceCollection()
            .AddSingleton(_snapshots.Object)
            .AddSingleton(_ledger.Object)
            .AddSingleton(_store.Object)
            .AddSingleton(_statuses.Object)
            .AddSingleton(_treatments.Object)
            .BuildServiceProvider();
        return await new RefoldCareLinkPumpClockSpansJob(
                NullLogger<RefoldCareLinkPumpClockSpansJob>.Instance, clocksPerRun: clocksPerRun)
            .RunAsync(new JobRun(Tenant, cursor, attempts, provider, new DateTimeOffset(Now)), CancellationToken.None);
    }
}
