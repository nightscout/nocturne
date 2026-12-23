using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Basal;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Mocks;

namespace Nocturne.Core.Clinical.Tests.Statistics;

/// <summary>
/// A suspend stored with a rate above 0 delivered nothing, in the totals as in insulin on board. The worked row is
/// two hours at a stored 1.5 U/h over a schedule of 1 U/h, whose totals read 3 U.
/// </summary>
public class SuspendedRateAgreementTests
{
    private static readonly DateTime Start = new(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime DayStart = Start.Date;
    private static readonly long Until = new DateTimeOffset(Start.AddHours(12)).ToUnixTimeMilliseconds();

    private static TempBasal Suspend(double? rate) => new()
    {
        StartTimestamp = Start,
        EndTimestamp = Start.AddHours(2),
        Rate = rate,
        ScheduledRate = 1,
        Origin = TempBasalOrigin.Suspended,
    };

    private static double? BasalIob(TempBasal temp)
    {
        var at = temp.EndMills!.Value;
        var calculator = new IobCalculator(
            Mock.Of<ITherapySettingsResolver>(), Mock.Of<ISensitivityResolver>(), Mock.Of<IBasalSegmentService>(),
            Mock.Of<IApsSnapshotRepository>(), Mock.Of<IPumpSnapshotRepository>(), MockStateSpans.Empty().Object);
        return calculator.FromTempBasals([temp], new TherapySnapshot(3.0, 30.0, null, null, 0, null, null), (_, _) => 1.0, at, at).BasalIob;
    }

    [Theory]
    [InlineData(1.5)]
    [InlineData(0d)]
    [InlineData(null)]
    public void The_totals_and_insulin_on_board_read_it_as_nothing_delivered(double? stored)
    {
        var suspend = Suspend(stored);
        var statistics = new StatisticsService(TimeProvider.System);

        StatisticsService.GetTempBasalInsulin(suspend).Should().Be(0);

        var analysis = statistics.CalculateBasalAnalysis(
            [suspend], PumpSuspensions.None, DayStart, DayStart.AddDays(1), Until, TimeZoneInfo.Utc);
        (analysis.Stats.TotalDelivered, analysis.Stats.MaxRate).Should().Be((0d, 0d));
        (analysis.TempBasalInfo.Total, analysis.TempBasalInfo.ZeroTemps, analysis.TempBasalInfo.HighTemps).Should().Be((1, 1, 0));

        var hourly = statistics.CalculateHourlyInsulinDelivery(
            [suspend], PumpSuspensions.None, [], [], DayStart, DayStart.AddDays(1), Until, TimeZoneInfo.Utc);
        hourly.Should().BeEquivalentTo(statistics.CalculateHourlyInsulinDelivery(
            [Suspend(0)], PumpSuspensions.None, [], [], DayStart, DayStart.AddDays(1), Until, TimeZoneInfo.Utc));

        BasalIob(suspend).Should().Be(BasalIob(Suspend(0))).And.BeNegative("two hours of scheduled basal were withheld");
    }
}
