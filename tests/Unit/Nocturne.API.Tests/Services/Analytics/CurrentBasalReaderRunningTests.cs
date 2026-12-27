using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Mocks;

namespace Nocturne.API.Tests.Services.Analytics;

/// <summary>What temp basal runs at an instant, and whether none running is an answer.</summary>
[Trait("Category", "Unit")]
public class CurrentBasalReaderRunningTests
{
    private static readonly DateTime Now = new(2026, 3, 22, 12, 0, 0, DateTimeKind.Utc);

    private readonly Mock<ITempBasalRepository> _temps = new();
    private readonly Mock<IBolusRepository> _boluses = new();
    private readonly Mock<IStateSpanRepository> _spans = MockStateSpans.Empty();

    private CurrentBasalReader Reader(IBasalSegmentService? segments = null) =>
        CurrentBasalReaders.Over(InsulinDeliveryReaders.Over(
            _temps.Object, boluses: _boluses.Object, stateSpans: _spans.Object,
            basalSegments: segments ?? MockBasalSegments.Flat(0.8).Object));

    [Theory]
    [InlineData(-24, true)]
    [InlineData(-12.1, true)]
    [InlineData(-12, false)]
    [InlineData(0, false)]
    public async Task For_a_clamped_reader_none_running_is_an_answer_from_twelve_hours_after_the_edge(double hour, bool unknown)
    {
        var reads = new CategoryReadContext();
        reads.ClampMemberHistory();
        var delivery = InsulinDeliveryReaders.Over(_temps.Object, boluses: _boluses.Object, stateSpans: _spans.Object);

        async Task<RunningTempBasal> RunningAsync(ICategoryReadContext reader) =>
            await CurrentBasalReaders.Over(delivery, reads: reader, time: new FakeTimeProvider(Now))
                .ReadRunningAsync(Now.AddHours(hour), CancellationToken.None);

        (await RunningAsync(reads)).Should().Be(new RunningTempBasal(null, unknown));
        (await RunningAsync(new CategoryReadContext())).IsUnknown.Should().BeFalse();
    }

    [Theory]
    [InlineData(-21, 1.2, false)]
    [InlineData(-19, null, true)]
    public async Task For_a_clamped_reader_a_visible_temp_basal_is_the_answer_only_while_it_runs(double hour, double? rate, bool unknown)
    {
        PumpDeliveryStores.HoldTempBasals(_temps, Temp(22, 20));
        var reads = new CategoryReadContext();
        reads.ClampMemberHistory();
        var delivery = InsulinDeliveryReaders.Over(_temps.Object, boluses: _boluses.Object, stateSpans: _spans.Object);

        var running = await CurrentBasalReaders.Over(delivery, reads: reads, time: new FakeTimeProvider(Now))
            .ReadRunningAsync(Now.AddHours(hour), CancellationToken.None);

        (running.Piece?.Rate, running.IsUnknown).Should().Be((rate, unknown));
    }

    private static TempBasal Temp(double hoursAgo, double? endHoursAgo = null, double? rate = 1.2, string device = "loop") => new()
    {
        Id = Guid.NewGuid(),
        StartTimestamp = Now.AddHours(-hoursAgo),
        EndTimestamp = endHoursAgo is { } end ? Now.AddHours(-end) : null,
        Rate = rate,
        Device = device,
    };

    private void SuspendedFrom(double hoursAgo, double? endHoursAgo = null) =>
        PumpDeliveryStores.HoldPumpModeLikeTheRepository(_spans, new StateSpan
        {
            Id = Guid.NewGuid().ToString(),
            Category = StateSpanCategory.PumpMode,
            State = nameof(PumpModeState.Suspended),
            StartTimestamp = Now.AddHours(-hoursAgo),
            EndTimestamp = endHoursAgo is { } end ? Now.AddHours(-end) : null,
        });

    private async Task NothingRunsAsync(bool unknown) =>
        (await Reader().ReadRunningAsync(Now, CancellationToken.None))
            .Should().Be(new RunningTempBasal(null, unknown));

    [Fact]
    public async Task With_no_record_no_temp_basal_runs() => await NothingRunsAsync(unknown: false);

    [Theory]
    [InlineData(24)]
    [InlineData(30)]
    [InlineData(24 * 21)]
    public async Task An_open_temp_basal_whose_longest_run_has_passed_leaves_it_unknown(double hoursAgo)
    {
        PumpDeliveryStores.HoldTempBasals(_temps, Temp(hoursAgo));

        await NothingRunsAsync(unknown: true);
    }

    [Theory]
    [InlineData(30, 20, 19)]
    [InlineData(30, 2, 2)]
    [InlineData(500, 499, 498)]
    public async Task A_later_record_ends_an_open_temp_basal(double open, double later, double laterEnd)
    {
        PumpDeliveryStores.HoldTempBasals(_temps, Temp(open), Temp(later, laterEnd));

        await NothingRunsAsync(unknown: false);
    }

    /// <summary>A cancel of the basal, an alert on it and the basal shown now all read this.</summary>
    [Fact]
    public async Task An_extended_bolus_beside_the_basal_is_not_the_basal_that_runs()
    {
        var bolus = Temp(1, -1, 1.8);
        (bolus.ExtendedBolusRate, bolus.Origin) = (1, TempBasalOrigin.ExtendedBolus);
        PumpDeliveryStores.HoldTempBasals(_temps, bolus);
        await NothingRunsAsync(unknown: false);

        var temp = Temp(0.5, -0.5, 0.2);
        PumpDeliveryStores.HoldTempBasals(_temps, bolus, temp);

        (await Reader().ReadRunningAsync(Now, CancellationToken.None)).Piece!.Rate.Should().Be(0.2);
        (await Reader().ReadRunningRecordsAsync(Now, CancellationToken.None)).Select(t => t.Id).Should().Equal(temp.Id);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(45)]
    public async Task Extended_boluses_after_an_open_temp_basal_whose_longest_run_has_passed_leave_it_unknown(int boluses)
    {
        var beside = Enumerable.Range(0, boluses).Select(i =>
        {
            var bolus = Temp(200 - i, 199.5 - i, 1.8);
            (bolus.ExtendedBolusRate, bolus.Origin) = (1, TempBasalOrigin.ExtendedBolus);
            return bolus;
        });
        PumpDeliveryStores.HoldTempBasals(_temps, [Temp(300), .. beside]);

        await NothingRunsAsync(unknown: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_cancel_long_after_the_longest_run_leaves_nothing_unknown(bool suspended)
    {
        var cancel = Temp(40, 40, rate: 0);
        if (suspended)
            SuspendedFrom(80);
        PumpDeliveryStores.HoldTempBasals(_temps, suspended ? [cancel] : [Temp(80), cancel]);

        await NothingRunsAsync(unknown: false);
    }

    [Fact]
    public async Task A_temp_basal_with_an_end_of_its_own_24_hours_on_leaves_nothing_unknown()
    {
        PumpDeliveryStores.HoldTempBasals(_temps, Temp(25, 1));

        await NothingRunsAsync(unknown: false);
    }

    [Fact]
    public async Task A_mirrors_later_copy_does_not_hide_that_the_loops_open_temp_basal_ran_to_the_cap()
    {
        PumpDeliveryStores.HoldTempBasals(
            _temps,
            Temp(31, 30.8), Temp(30),
            Temp(30.2, 30.1, device: "mirror"), Temp(29.9, 29.5, device: "mirror"));

        await NothingRunsAsync(unknown: true);
    }

    [Fact]
    public async Task An_open_suspension_whose_longest_run_has_passed_leaves_it_unknown()
    {
        SuspendedFrom(25);

        await NothingRunsAsync(unknown: true);
    }

    [Fact]
    public async Task An_open_suspension_a_bolus_ended_leaves_nothing_unknown()
    {
        SuspendedFrom(25);
        PumpDeliveryStores.HoldBoluses(_boluses, new Bolus { Timestamp = Now.AddHours(-20), Insulin = 1 });

        await NothingRunsAsync(unknown: false);
    }

    [Fact]
    public async Task A_running_temp_basal_with_no_rate_is_unknown()
    {
        PumpDeliveryStores.HoldTempBasals(_temps, Temp(1, rate: null));

        var running = await Reader().ReadRunningAsync(Now, CancellationToken.None);

        running.IsUnknown.Should().BeTrue();
        running.Piece!.DeliveredRate().Should().BeNull();
    }

    [Fact]
    public async Task A_suspension_no_record_covers_runs_at_0_beside_the_scheduled_rate_and_is_no_record()
    {
        SuspendedFrom(0.5);

        var running = await Reader().ReadRunningAsync(Now, CancellationToken.None);

        running.IsUnknown.Should().BeFalse();
        running.Piece!.DeliveredRate().Should().Be(0);
        running.Piece!.ScheduledRate.Should().Be(0.8);
        running.Piece.RecordStartMills.Should().Be(Now.AddHours(-0.5).ToMills());
        (await Reader().ReadRunningRecordsAsync(Now, CancellationToken.None)).Should().BeEmpty();
    }

    [Fact]
    public async Task The_running_record_is_the_stored_one_and_not_the_piece_cut_from_it()
    {
        var stored = Temp(1);
        PumpDeliveryStores.HoldTempBasals(_temps, stored);

        var records = await Reader().ReadRunningRecordsAsync(Now, CancellationToken.None);

        records.Should().ContainSingle().Which.Should().BeSameAs(stored);
        stored.EndTimestamp.Should().BeNull();
    }

    [Fact]
    public async Task A_temp_basal_with_no_rate_that_a_suspension_stands_over_is_at_0_and_is_still_there_to_end()
    {
        var stored = Temp(1, -1, rate: null);
        PumpDeliveryStores.HoldTempBasals(_temps, stored);
        SuspendedFrom(0.5);

        var running = await Reader().ReadRunningAsync(Now, CancellationToken.None);

        running.IsUnknown.Should().BeFalse();
        running.Piece!.DeliveredRate().Should().Be(0);
        (await Reader().ReadRunningRecordsAsync(Now, CancellationToken.None))
            .Should().ContainSingle().Which.Should().BeSameAs(stored);
    }

    [Fact]
    public async Task An_open_temp_basal_and_its_running_copy_with_no_rate_are_both_there_to_end()
    {
        var open = Temp(0.5, device: "pump");
        var copy = Temp(0.4, -1, rate: null);
        copy.App = "AAPS";
        PumpDeliveryStores.HoldTempBasals(_temps, open, copy);

        (await Reader().ReadRunningRecordsAsync(Now, CancellationToken.None)).Should().Equal(open, copy);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(0.25)]
    public async Task An_open_temp_basal_with_no_rate_that_a_suspension_stands_over_is_not_there_to_end(double hoursAgo)
    {
        PumpDeliveryStores.HoldTempBasals(_temps, Temp(hoursAgo, rate: null));
        SuspendedFrom(0.5);

        (await Reader().ReadRunningRecordsAsync(Now, CancellationToken.None)).Should().BeEmpty();
    }

    /// <summary>The suspension leaves the records read at an instant between the two.</summary>
    [Theory]
    [InlineData(60, 35, 34, false)]
    [InlineData(40, 23, 22, true)]
    public async Task What_a_suspension_after_an_open_temp_basal_leaves_does_not_change_with_no_new_record(
        double temp, double suspended, double resumed, bool unknown)
    {
        PumpDeliveryStores.HoldTempBasals(_temps, Temp(temp));
        SuspendedFrom(suspended, resumed);

        foreach (var at in new[] { Now.AddHours(-10), Now, Now.AddDays(30) })
        {
            (await Reader().ReadRunningAsync(at, CancellationToken.None))
                .Should().Be(new RunningTempBasal(null, unknown), at.ToString("O"));
        }
    }

    [Theory]
    [InlineData(null, 29, 3)]
    [InlineData(50, 60, 10)]
    public async Task A_recorded_resume_after_more_than_24_hours_leaves_nothing_unknown(
        int? openTemp, double suspended, double resumed)
    {
        TempBasal[] temps = openTemp is { } hoursAgo ? [Temp(hoursAgo)] : [];
        PumpDeliveryStores.HoldTempBasals(_temps, temps);
        SuspendedFrom(suspended, resumed);

        foreach (var at in new[] { Now, Now.AddDays(30) })
        {
            (await Reader().ReadRunningAsync(at, CancellationToken.None))
                .Should().Be(new RunningTempBasal(null, IsUnknown: false), at.ToString("O"));
        }
    }

    [Fact]
    public async Task A_schedule_that_cannot_be_read_leaves_a_suspension_at_0_with_no_scheduled_rate()
    {
        SuspendedFrom(0.5);
        var segments = new Mock<IBasalSegmentService>();
        segments
            .Setup(s => s.GetSegmentsAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Throws(new InvalidOperationException("no schedule"));

        var running = await Reader(segments.Object).ReadRunningAsync(Now, CancellationToken.None);

        running.IsUnknown.Should().BeFalse();
        running.Piece!.DeliveredRate().Should().Be(0);
        running.Piece!.ScheduledRate.Should().BeNull();
    }

    private static readonly ScheduleEntry[] ChangesTenMinutesAgo =
        [new() { Time = "00:00", Value = 0.5 }, new() { Time = "11:50", Value = 0.8 }];

    [Theory]
    [InlineData(TempBasalOrigin.Manual)]
    [InlineData(TempBasalOrigin.Algorithm)]
    public async Task A_record_with_no_scheduled_rate_runs_beside_the_schedule_of_now_as_the_dashboard_shows_it(
        TempBasalOrigin origin)
    {
        var stored = Temp(1);
        stored.Origin = origin;
        PumpDeliveryStores.HoldTempBasals(_temps, stored);
        var reader = Reader(MockBasalSegments.Of(ChangesTenMinutesAgo).Object);

        var running = await reader.ReadRunningAsync(Now, CancellationToken.None);

        running.Piece!.ScheduledRate.Should().Be(0.8);
        running.Piece.Origin.Should().Be(origin);
        (await reader.ReadAsync(Now.ToMills(), CancellationToken.None))!.ScheduledRate.Should().Be(0.8);
    }

    [Fact]
    public async Task A_scheduled_rate_the_record_has_is_kept_and_the_schedule_is_not_read()
    {
        var stored = Temp(1);
        stored.ScheduledRate = 0.6;
        PumpDeliveryStores.HoldTempBasals(_temps, stored);
        var segments = MockBasalSegments.Flat(0.8);

        var running = await Reader(segments.Object).ReadRunningAsync(Now, CancellationToken.None);

        running.Piece!.ScheduledRate.Should().Be(0.6);
        segments.VerifyNoOtherCalls();
    }
}
