using Nocturne.API.Services.Analytics;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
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

    private CurrentBasalReader Reader() =>
        CurrentBasalReaders.Over(InsulinDeliveryReaders.Over(
            _temps.Object, boluses: _boluses.Object, stateSpans: _spans.Object, basalSegments: MockBasalSegments.Flat(0.8).Object));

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
        running.Piece.ScheduledRate.Should().Be(0.8);
        running.Piece.RecordStartMills.Should().Be(Now.AddHours(-0.5).ToMills());
        (await Reader().ReadRunningRecordAsync(Now, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task The_running_record_is_the_stored_one_and_not_the_piece_cut_from_it()
    {
        var stored = Temp(1);
        PumpDeliveryStores.HoldTempBasals(_temps, stored);

        var record = await Reader().ReadRunningRecordAsync(Now, CancellationToken.None);

        record.Should().BeSameAs(stored);
        record!.EndTimestamp.Should().BeNull();
    }
}
