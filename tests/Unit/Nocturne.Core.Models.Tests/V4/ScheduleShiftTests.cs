using FluentAssertions;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Models.Tests.V4;

public class ScheduleShiftTests
{
    private const long Hour = 3_600_000;
    private const long Minute = 60_000;
    private static readonly long Midnight = new DateTimeOffset(2024, 1, 15, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
    private static readonly TimeZoneInfo Sydney = TimeZoneHelper.GetTimeZoneInfoFromId("Australia/Sydney");

    [Fact]
    public void APlusTwoHourShift_ReadsTheSixOClockEntryAtEight()
    {
        ScheduleShift.SecondOfDayAt(Midnight + 8 * Hour, null, 2 * Hour).Should().Be(6 * 3600);
        ScheduleShift.SecondOfDayAt(Midnight + 8 * Hour - Minute, null, 2 * Hour).Should().Be(6 * 3600 - 60);
    }

    [Fact]
    public void AMinusTwoHourShift_ReadsTheSixOClockEntryAtFour() =>
        ScheduleShift.SecondOfDayAt(Midnight + 4 * Hour, null, -2 * Hour).Should().Be(6 * 3600);

    [Fact]
    public void AShiftPastMidnight_WrapsWithinTheDay()
    {
        ScheduleShift.SecondOfDayAt(Midnight + Hour, null, 2 * Hour).Should().Be(23 * 3600);
        ScheduleShift.SecondOfDayAt(Midnight + 23 * Hour, null, -2 * Hour).Should().Be(3600);
    }

    [Fact]
    public void TheLookup_ReadsTheLocalTimeOfDay() =>
        ScheduleShift.SecondOfDayAt(Midnight, Sydney, 2 * Hour).Should().Be(9 * 3600,
            "UTC midnight in January is 11:00 in Sydney, which a +2 h shift reads at 09:00");

    [Theory]
    [InlineData(2.5, 2)]
    [InlineData(-2.5, -2)]
    [InlineData(26, 2)]
    [InlineData(-26, -2)]
    [InlineData(0.9, 0)]
    public void TheShift_IsCutToWholeHoursTowardsZero_WithinADay(double hours, int expected) =>
        ScheduleShift.WholeHours((long)(hours * Hour)).Should().Be(expected);

    [Theory]
    [InlineData(29_999, 0)]
    [InlineData(30_000, 60_000)]
    [InlineData(89_999, 60_000)]
    [InlineData(-30_000, 0)]
    [InlineData(-30_001, -60_000)]
    public void ATime_IsReadAtItsNearestMinute_AHalfMinuteRoundingUp(long offset, long expected) =>
        ScheduleShift.NearestMinute(Midnight + offset).Should().Be(Midnight + expected);

    [Theory]
    [InlineData(-29_999, 0)]
    [InlineData(-30_000, 0)]
    [InlineData(-30_001, -60_000)]
    [InlineData(-90_000, -60_000)]
    [InlineData(-90_001, -120_000)]
    public void ATimeBefore1970_IsReadAtItsNearestMinuteToo(long mills, long expected) =>
        ScheduleShift.NearestMinute(mills).Should().Be(expected);

    [Fact]
    public void AnEntry_TakesEffectHalfAMinuteBeforeItsShiftedTime()
    {
        var day = new DateOnly(2024, 1, 15);

        var start = ScheduleShift.TakesEffectAt(day, 6 * 3600, TimeZoneInfo.Utc, 2 * Hour);

        start.Should().Be(Midnight + 8 * Hour - 30_000);
        ScheduleShift.SecondOfDayAt(start, null, 2 * Hour).Should().Be(6 * 3600);
        ScheduleShift.SecondOfDayAt(start - 1, null, 2 * Hour).Should().Be(6 * 3600 - 60);
    }

    [Fact]
    public void AnEntry_TakesEffectThatManyHoursLaterInTheDay()
    {
        ScheduleShift.TakesEffectAtSecond(6 * 3600, 2 * Hour).Should().Be(8 * 3600);
        ScheduleShift.TakesEffectAtSecond(23 * 3600, 2 * Hour).Should().Be(3600);
        ScheduleShift.TakesEffectAtSecond(3600, -2 * Hour).Should().Be(23 * 3600);
    }

    [Fact]
    public void BasalScalesByThePercentage_AndSensitivityByItsInverse()
    {
        ScheduleShift.Basal(1.0, 150).Should().BeApproximately(1.5, 1e-12);
        ScheduleShift.Inverse(45, 150).Should().BeApproximately(30, 1e-12);
    }

    [Fact]
    public void ANonPositivePercentage_LeavesAnInverseValueUnscaled()
    {
        ScheduleShift.Inverse(45, 0).Should().Be(45);
        ScheduleShift.Inverse(45, -10).Should().Be(45);
    }
}
