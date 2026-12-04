using Nocturne.API.Services.Analytics;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Models.Basal;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Mocks;

namespace Nocturne.API.Tests.Services.Analytics;

[Trait("Category", "Unit")]
public class ScheduledBasalFillTests
{
    private static readonly DateTime Start = new(2026, 7, 4, 0, 0, 0, DateTimeKind.Utc);
    private const long Hour = 60 * 60 * 1000;
    private static readonly long T0 = Start.ToMills();

    private readonly InsulinDeliveryReader _reader = InsulinDeliveryReaders.Over();

    private static BasalSegment Schedule(double fromHours, double toHours, double rate) =>
        new(T0 + (long)(fromHours * Hour), T0 + (long)(toHours * Hour), rate, rate, "Default");

    private static TempBasal Temp(double fromHours, double toHours, double rate, string? device = null) => new()
    {
        StartTimestamp = Start.AddHours(fromHours),
        EndTimestamp = Start.AddHours(toHours),
        Rate = rate,
        Origin = TempBasalOrigin.Algorithm,
        Device = device,
    };

    private static Bolus BolusAt(double hours) =>
        new() { Timestamp = Start.AddHours(hours), Insulin = 0.2, Kind = BolusKind.Algorithm };

    private static List<(double From, double To, double? Rate)> Hours(IEnumerable<TempBasal> pieces) =>
        [.. pieces.Select(p => ((p.StartMills - T0) / (double)Hour, (p.EndMills!.Value - T0) / (double)Hour, p.Rate))];

    private Task<ScheduledBasalFill> FillAsync(
        IEnumerable<TempBasal> temps, PumpSuspensions suspensions, double endHours, double untilHours, params BasalSegment[] schedule) =>
        FillAsync(temps, [], suspensions, endHours, untilHours, schedule);

    private Task<ScheduledBasalFill> FillAsync(
        IEnumerable<TempBasal> temps,
        IEnumerable<Bolus> boluses,
        PumpSuspensions suspensions,
        double endHours,
        double untilHours,
        params BasalSegment[] schedule) =>
        _reader.ScheduledBasalFillAsync(
            temps, boluses, suspensions, Start, Start.AddHours(endHours), T0 + (long)(untilHours * Hour), CancellationToken.None, schedule);

    [Fact]
    public async Task TheSchedule_FillsOnlyTheTimeNoTempOrSuspensionCovers()
    {
        var suspensions = PumpSuspensions.Of([MockStateSpans.Suspension(T0 + 4 * Hour, T0 + 5 * Hour)]);

        var fill = await FillAsync([Temp(0, 2, 3.0)], suspensions, 6, 6, Schedule(0, 6, 1.0));

        Hours(fill.Pieces).Should().Equal((2, 4, 1.0), (5, 6, 1.0));
        fill.Uncounted.Should().BeFalse();
    }

    [Fact]
    public async Task ASchedule_ReadOverMoreThanTheWindow_IsCutToIt()
    {
        var fill = await FillAsync([], PumpSuspensions.None, 6, 6, Schedule(-2, 3, 1.0), Schedule(3, 9, 2.0));

        Hours(fill.Pieces).Should().Equal((0, 3, 1.0), (3, 6, 2.0));
    }

    [Fact]
    public async Task UncoveredTimeWithNoSchedule_IsUncounted()
    {
        var fill = await FillAsync([Temp(0, 1, 3.0)], PumpSuspensions.None, 6, 6, Schedule(0, 3, 1.0));

        Hours(fill.Pieces).Should().Equal((1, 3, 1.0));
        fill.Uncounted.Should().BeTrue();
    }

    [Fact]
    public async Task TimeWithNoScheduleUnderATemp_IsCounted()
    {
        var fill = await FillAsync([Temp(3, 6, 0.5)], PumpSuspensions.None, 6, 6, Schedule(0, 3, 1.0));

        fill.Uncounted.Should().BeFalse();
    }

    [Fact]
    public async Task TimeAfterUntil_IsNotUncounted()
    {
        var fill = await FillAsync([], PumpSuspensions.None, 6, 3, Schedule(0, 3, 1.0));

        fill.Uncounted.Should().BeFalse();
    }

    [Fact]
    public async Task OnALoop_TheTimeBeforeItsFirstTemp_IsNeitherFilledNorUncounted()
    {
        var fill = await FillAsync([Temp(3, 4, 2.0)], PumpSuspensions.None, 6, 6, Schedule(2, 6, 1.0));

        Hours(fill.Pieces).Should().Equal((4, 6, 1.0));
        fill.Uncounted.Should().BeFalse();
    }

    [Fact]
    public async Task OnALoop_TheTimeBeforeItsFirstAlgorithmBolus_IsNotFilled()
    {
        var fill = await FillAsync([], [BolusAt(2), BolusAt(4)], PumpSuspensions.None, 6, 6, Schedule(0, 6, 1.0));

        Hours(fill.Pieces).Should().Equal((2, 6, 1.0));
    }

    [Fact]
    public async Task OnALoop_ATempReadBeforeTheWindow_FillsTheWindowFromItsStart()
    {
        var fill = await FillAsync([Temp(-2, -1, 2.0), Temp(2, 3, 0.5)], PumpSuspensions.None, 6, 6, Schedule(0, 6, 1.0));

        Hours(fill.Pieces).Should().Equal((0, 2, 1.0), (3, 6, 1.0));
    }

    [Fact]
    public async Task APumpWithNoTempOrAlgorithmBolus_IsFilledOverTheWholeWindow()
    {
        var fill = await FillAsync([], [], PumpSuspensions.None, 6, 6, Schedule(0, 6, 1.0));

        Hours(fill.Pieces).Should().Equal((0, 6, 1.0));
        fill.Uncounted.Should().BeFalse();
    }

    [Fact]
    public async Task AnUploadGapAfterTheLoopsFirstRecord_IsFilled()
    {
        var fill = await FillAsync(
            [Temp(1, 2, 2.0), Temp(20, 21, 0.5)], PumpSuspensions.None, 24, 24, Schedule(0, 24, 1.0));

        Hours(fill.Pieces).Should().Equal((2, 20, 1.0), (21, 24, 1.0));
    }

    /// <summary>
    /// A device-less stream of two records overlaps a stream of three, which steps the rate more finely and
    /// wins. The three fill pieces would outrank it if they joined the device-less stream.
    /// </summary>
    [Fact]
    public async Task TheFill_IsAStreamOfItsOwn_SoTheRealStreamsRankAsWithoutIt()
    {
        TempBasal[] records =
        [
            Temp(1, 3, 2.0),
            Temp(5, 6, 2.0),
            Temp(2, 2.5, 0.5, "pump-b"),
            Temp(2.5, 2.8, 0.5, "pump-b"),
            Temp(2.8, 3, 0.5, "pump-b"),
        ];
        var fill = await FillAsync(records, PumpSuspensions.None, 24, 24, Schedule(0, 12, 1.0), Schedule(12, 24, 0.8));
        var until = T0 + 24 * Hour;

        var withFill = StatisticsService.DeliveredWithin(records.Concat(fill.Pieces), PumpSuspensions.None, Start, until)
            .Where(p => p.Origin != TempBasalOrigin.Scheduled);

        Hours(withFill).Should().Equal(Hours(StatisticsService.DeliveredWithin(records, PumpSuspensions.None, Start, until)));
        fill.Pieces.Should().HaveCount(3);
    }
}
