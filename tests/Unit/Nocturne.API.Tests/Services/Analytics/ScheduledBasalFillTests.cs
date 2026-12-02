using Nocturne.API.Services.Analytics;
using Nocturne.API.Tests.TestDoubles;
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

    private static TempBasal Temp(double fromHours, double toHours, double rate) => new()
    {
        StartTimestamp = Start.AddHours(fromHours),
        EndTimestamp = Start.AddHours(toHours),
        Rate = rate,
        Origin = TempBasalOrigin.Algorithm,
    };

    private static List<(double From, double To, double? Rate)> Hours(IEnumerable<TempBasal> pieces) =>
        [.. pieces.Select(p => ((p.StartMills - T0) / (double)Hour, (p.EndMills!.Value - T0) / (double)Hour, p.Rate))];

    private Task<ScheduledBasalFill> FillAsync(
        IEnumerable<TempBasal> temps, PumpSuspensions suspensions, double endHours, double untilHours, params BasalSegment[] schedule) =>
        _reader.ScheduledBasalFillAsync(
            temps, suspensions, Start, Start.AddHours(endHours), T0 + (long)(untilHours * Hour), CancellationToken.None, schedule);

    [Fact]
    public async Task TheSchedule_FillsOnlyTheTimeNoTempOrSuspensionCovers()
    {
        var suspensions = PumpSuspensions.Of([MockStateSpans.Suspension(T0 + 4 * Hour, T0 + 5 * Hour)]);

        var fill = await FillAsync([Temp(1, 2, 3.0)], suspensions, 6, 6, Schedule(0, 6, 1.0));

        Hours(fill.Pieces).Should().Equal((0, 1, 1.0), (2, 4, 1.0), (5, 6, 1.0));
        fill.Uncounted.Should().BeFalse();
    }

    [Fact]
    public async Task UncoveredTimeWithNoSchedule_IsUncounted()
    {
        var fill = await FillAsync([Temp(1, 2, 3.0)], PumpSuspensions.None, 6, 6, Schedule(0, 3, 1.0));

        Hours(fill.Pieces).Should().Equal((0, 1, 1.0), (2, 3, 1.0));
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
}
