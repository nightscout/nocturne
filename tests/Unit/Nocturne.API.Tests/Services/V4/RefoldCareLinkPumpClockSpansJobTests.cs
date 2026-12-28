using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Nocturne.API.Services.V4;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Tests.Shared.Logging;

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

    private readonly Mock<IJobLedger> _ledger = new();
    private readonly Mock<IStateSpanRepository> _store = new();
    private readonly Mock<IDeviceStatusService> _statuses = new();
    private readonly Mock<ITreatmentService> _treatments = new();
    private readonly ListLogger<RefoldCareLinkPumpClockSpansJob> _written = new();
    private readonly List<string> _calls = [];
    private DateTime? _windowFrom;

    public RefoldCareLinkPumpClockSpansJobTests()
    {
        Misdated(null);
        _store.Setup(s => s.GetPumpModeWindowStartAsync(It.IsAny<DateTime>(), It.IsAny<PumpFoldSpans>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime from, PumpFoldSpans spans, CancellationToken _) =>
            {
                _calls.Add($"window {spans}");
                _windowFrom ??= from;
                return from;
            });
        _statuses.Setup(d => d.PumpSuspensionWindowStartAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime from, DateTime _, CancellationToken _) => from);
        _store.Setup(s => s.ResetPumpModeSpansAsync(It.IsAny<DateTime>(), It.IsAny<WriteOrigin>(), It.IsAny<PumpFoldSpans>(), It.IsAny<CancellationToken>()))
            .Callback((DateTime from, WriteOrigin _, PumpFoldSpans spans, CancellationToken _) => _calls.Add($"reset {from:HH:mm} {spans}"))
            .ReturnsAsync(0);
        _store.Setup(s => s.CarryPumpModeSpansAsync(It.IsAny<IReadOnlyDictionary<string, DateTime>>(), It.IsAny<WriteOrigin>(), It.IsAny<PumpFoldSpans>(), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyDictionary<string, DateTime> opened, WriteOrigin _, PumpFoldSpans spans, CancellationToken _) =>
                _calls.Add($"carry {string.Join(",", opened.Keys.Order(StringComparer.Ordinal))} {spans}"))
            .ReturnsAsync(0);
        _store.Setup(s => s.CarryPumpModeSpansFromAsync(It.IsAny<DateTime>(), It.IsAny<WriteOrigin>(), It.IsAny<PumpFoldSpans>(), It.IsAny<CancellationToken>()))
            .Callback((DateTime from, WriteOrigin _, PumpFoldSpans spans, CancellationToken _) => _calls.Add($"carry from {from:HH:mm} {spans}"))
            .ReturnsAsync(0);
        _store.Setup(s => s.KeepPumpModeSpanEndsAsync(It.IsAny<DateTime>(), It.IsAny<WriteOrigin>(), It.IsAny<PumpFoldSpans>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback((DateTime from, WriteOrigin _, PumpFoldSpans spans, bool moved, CancellationToken _) =>
                _calls.Add($"ends {from:HH:mm} {spans}{(moved ? " moved" : "")}"))
            .ReturnsAsync(0);
        _statuses.Setup(d => d.ReplayPumpModesAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<WriteOrigin>(), true, It.IsAny<PumpFoldSpans?>(), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyCollection<Guid> _, WriteOrigin _, bool _, PumpFoldSpans? rebuilt, CancellationToken _) =>
                _calls.Add($"statuses {rebuilt}"))
            .ReturnsAsync(new HashSet<string>());
        _statuses.Setup(d => d.GetPumpSuspensionInputsAsync(It.IsAny<DateTime>(), It.IsAny<DateTime?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _treatments.Setup(d => d.GetPumpSuspensionInputsAsync(It.IsAny<DateTime>(), It.IsAny<DateTime?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
    }

    [Fact]
    public async Task With_no_misdated_clock_the_job_is_done_without_asking_the_ledger()
    {
        (await RunAsync(cursor: null)).Should().Be(JobOutcome.Done);

        _ledger.VerifyNoOtherCalls();
        _calls.Should().BeEmpty();
    }

    [Fact]
    public async Task While_the_cut_short_rebuild_has_still_to_run_the_job_waits_finds_no_window_and_warns()
    {
        Misdated(TimeSpan.FromHours(2));
        Pending(true);

        (await RunAsync(cursor: null)).Should().Be(
            JobOutcome.Resume(null, new DateTimeOffset(Now) + PumpModeSpanRefold.PendingRecheck));

        _calls.Should().BeEmpty();
        _written.Warnings.Should().ContainSingle();
    }

    /// <summary>
    /// The loop-mode spans follow one another with starts off the minute. The window is rounded down once
    /// the search ends, not within it, where each rounding would fall inside the span before and draw the
    /// window back through the whole line.
    /// </summary>
    [Fact]
    public async Task The_window_is_rounded_to_the_minute_once_the_search_ends()
    {
        Misdated(TimeSpan.FromHours(2));
        Pending(false);
        var boundaries = Enumerable.Range(-10, 210)
            .Select(i => First.AddHours(-1).AddMinutes(-7.5 * i).AddSeconds(-20))
            .Order()
            .ToList();
        var asked = 0;
        _store.Setup(s => s.GetPumpModeWindowStartAsync(It.IsAny<DateTime>(), It.IsAny<PumpFoldSpans>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime from, PumpFoldSpans _, CancellationToken _) =>
            {
                asked++;
                var start = from;
                for (var i = boundaries.Count - 2; i >= 0; i--)
                {
                    if (boundaries[i] < start && boundaries[i + 1] > start)
                        start = boundaries[i];
                }

                return start;
            });

        var outcome = await RunAsync(cursor: null);

        var straddled = boundaries.Last(b => b < First.AddHours(-1));
        outcome.Should().Be(JobOutcome.Resume(new JobCursor(Id: Guid.Empty, Page: Minute(straddled)), Now));
        asked.Should().BeLessThan(3);
    }

    /// <summary>
    /// A pump behind UTC dated its spans before the snapshot, so the window starts that far back, and an hour
    /// more for a change of offset, and takes the loop-mode spans as well as the suspensions.
    /// </summary>
    [Fact]
    public async Task The_window_of_a_pump_behind_utc_starts_where_its_misdated_spans_can_start()
    {
        Misdated(TimeSpan.FromHours(-7));
        Pending(false);

        var outcome = await RunAsync(cursor: null);

        outcome.Should().Be(JobOutcome.Resume(new JobCursor(Id: Guid.Empty, Page: Minute(First.AddHours(-8))), Now));
        _calls.Should().Equal($"window {PumpFoldSpans.SuspensionsAndLoopModes}");
        _windowFrom.Should().Be(First.AddHours(-8), "the search runs on the unrounded start");
    }

    [Fact]
    public async Task The_window_of_a_pump_ahead_of_utc_starts_an_hour_before_its_first_misdated_snapshot()
    {
        Misdated(TimeSpan.FromHours(2));
        Pending(false);

        var outcome = await RunAsync(cursor: null);

        outcome.Should().Be(JobOutcome.Resume(new JobCursor(Id: Guid.Empty, Page: Minute(First.AddHours(-1))), Now));
    }

    [Fact]
    public async Task A_correction_run_pages_the_clocks_by_date_and_resumes_after_the_last_read()
    {
        var after = (First, Guid.CreateVersion7());
        var last = (First.AddMinutes(15), Guid.CreateVersion7());
        Corrects(after, last);

        var outcome = await RunAsync(Correcting(after), clocksPerRun: 3);

        outcome.Should().Be(JobOutcome.Resume(Correcting(last), Now));
        _statuses.Verify(s => s.CorrectCareLinkClocksAsync(after, 3, It.IsAny<CancellationToken>()));
        _calls.Should().BeEmpty("the spans are rebuilt once every clock is corrected");
        _written.Messages.Should().Equal($"Corrected 2 CareLink pump clock(s) for tenant {Tenant.TenantId}");
    }

    /// <summary>The second is what a run of an older version left, which walked by row id.</summary>
    [Theory]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    [InlineData("0194c000-0000-7000-8000-000000000001")]
    public async Task A_cursor_with_no_date_corrects_from_the_first_snapshot(string id)
    {
        Corrects(null, null);

        (await RunAsync(new JobCursor(Id: Guid.Parse(id), Page: FromMinute)))
            .Should().Be(JobOutcome.Resume(new JobCursor(Page: FromMinute), Now));
        _statuses.Verify(s => s.CorrectCareLinkClocksAsync(null, It.IsAny<int>(), It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task The_last_correction_page_leaves_the_window_to_be_reset()
    {
        var after = (First, Guid.CreateVersion7());
        Corrects(after, null);

        (await RunAsync(Correcting(after))).Should().Be(JobOutcome.Resume(new JobCursor(Page: FromMinute), Now));
    }

    [Fact]
    public async Task The_reset_takes_the_loop_mode_spans_as_well_as_the_suspensions()
    {
        Inputs(Record(arrived: 1));

        (await RunAsync(new JobCursor(Page: FromMinute)))
            .Should().Be(JobOutcome.Resume(new JobCursor(At: PumpModeSpanRefold.ResetDone, Page: FromMinute), Now));

        _calls.Should().Equal($"reset 09:00 {PumpFoldSpans.SuspensionsAndLoopModes}");
    }

    /// <summary>
    /// A fold carries both spans a snapshot can open, its suspension and its loop mode, and the last run keeps
    /// the replaced rows' ends moved as the starts moved.
    /// </summary>
    [Fact]
    public async Task A_fold_carries_the_loop_mode_key_of_each_snapshot_too()
    {
        var record = Record(arrived: 1);
        Inputs(record);

        (await RunAsync(new JobCursor(At: PumpModeSpanRefold.ResetDone, Page: FromMinute)))
            .Should().Be(JobOutcome.Done);

        var keys = string.Join(",", new[] { PumpSuspensionSpanKeys.OfStatus(record.Id), PumpModeSpanKeys.Of(record.Id) }
            .Order(StringComparer.Ordinal));
        _calls.Should().Equal(
            $"statuses {PumpFoldSpans.SuspensionsAndLoopModes}",
            $"carry {keys} {PumpFoldSpans.SuspensionsAndLoopModes}",
            $"carry from 09:00 {PumpFoldSpans.SuspensionsAndLoopModes}",
            $"ends 09:00 {PumpFoldSpans.SuspensionsAndLoopModes} moved");
    }

    private static int Minute(DateTime at) =>
        (int)((at.AddTicks(-(at.Ticks % TimeSpan.TicksPerMinute)) - DateTime.UnixEpoch).Ticks / TimeSpan.TicksPerMinute);

    private static StoredArrival Record(int arrived) =>
        new(Guid.CreateVersion7(), First.AddMinutes(arrived), First, "s");

    private void Inputs(params StoredArrival[] records)
    {
        _statuses.Setup(d => d.GetPumpSuspensionInputsAsync(It.IsAny<DateTime>(), It.IsAny<DateTime?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime _, DateTime? after, int _, CancellationToken _) =>
                [.. records.Where(r => after is null || r.ArrivedAt > after)]);
        _statuses.Setup(d => d.GetPumpModeTransitionsAsync(It.IsAny<DateTime>(), It.IsAny<DateTime?>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(records.Select(r => r.Id).ToHashSet());
    }

    private void Pending(bool pending) =>
        _ledger.Setup(l => l.IsPendingAsync(RefoldCutShortPumpModeSpansJob.JobName, Tenant.TenantId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(pending);

    private static JobCursor Correcting((DateTime At, Guid Id) after) =>
        new(At: new DateTimeOffset(after.At), Id: after.Id, Page: FromMinute);

    private void Corrects((DateTime, Guid)? after, (DateTime, Guid)? last) =>
        _statuses.Setup(s => s.CorrectCareLinkClocksAsync(after, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((last, 2));

    /// <summary>The first misdated CareLink snapshot, dated <see cref="First"/>, misdated by <paramref name="offset"/>; none when null.</summary>
    private void Misdated(TimeSpan? offset) =>
        _statuses.Setup(s => s.FindFirstMisdatedCareLinkClockAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(offset is { } by ? (First, by) : null);

    private async Task<JobOutcome> RunAsync(JobCursor? cursor, int clocksPerRun = RefoldCareLinkPumpClockSpansJob.ClocksPerRun, int attempts = 0)
    {
        await using var provider = new ServiceCollection()
            .AddSingleton(_ledger.Object)
            .AddSingleton(_store.Object)
            .AddSingleton(_statuses.Object)
            .AddSingleton(_treatments.Object)
            .BuildServiceProvider();
        return await new RefoldCareLinkPumpClockSpansJob(_written, clocksPerRun: clocksPerRun)
            .RunAsync(new JobRun(Tenant, cursor, attempts, provider, new DateTimeOffset(Now)), CancellationToken.None);
    }
}
